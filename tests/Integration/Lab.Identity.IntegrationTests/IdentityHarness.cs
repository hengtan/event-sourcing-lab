extern alias accounts;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Auth;
using Lab.Identity.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using AccountsProgram = accounts::Program;

namespace Lab.Identity.IntegrationTests;

internal sealed class RemoteIpFilter : IStartupFilter
{
    public const string Header = "X-Test-Remote-Ip";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, pipeline) =>
        {
            if (context.Request.Headers[Header].FirstOrDefault() is { Length: > 0 } ip)
            {
                context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(ip);
            }

            await pipeline();
        });
        next(app);
    };
}

internal static class Harness
{
    public const string SigningKey = "identity-integration-test-signing-key-0123456789";
    public const string Password = "a long enough password";

    public static readonly string TestPepper = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    public static WebApplicationFactory<Program> IdentityFactory(
        Dictionary<string, string?>? config = null, ITokenRevocationStore? revocations = null, TimeProvider? clock = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:SigningKey", SigningKey);
            b.UseSetting("Email:Provider", "fake");
            b.UseSetting("Email:DevOutbox", "true");
            b.UseSetting("RateLimit:Global:Permit", "100000");
            b.UseSetting("RateLimit:Login:Permit", "100000");
            b.UseSetting("RateLimit:Register:Permit", "100000");
            b.UseSetting("RateLimit:Refresh:Permit", "100000");
            b.UseSetting("RateLimit:Confirm:Permit", "100000");
            b.UseSetting("RateLimit:Resend:Permit", "100000");
            b.UseSetting("RateLimit:PasswordResetRequest:Permit", "100000");
            b.UseSetting("RateLimit:PasswordReset:Permit", "100000");
            b.UseSetting("PasswordHashing:Argon2:MemoryKiB", "19456");
            b.UseSetting("PasswordHashing:Argon2:Iterations", "2");
            b.UseSetting("PasswordHashing:Argon2:Parallelism", "1");
            b.UseSetting("PasswordHashing:Pepper:Keys:0:Id", "test");
            b.UseSetting("PasswordHashing:Pepper:Keys:0:Secret", TestPepper);
            foreach (var (key, value) in config ?? [])
            {
                b.UseSetting(key, value);
            }

            b.ConfigureServices(services =>
            {
                services.AddTransient<IStartupFilter, RemoteIpFilter>();
                if (clock is not null)
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton(clock);
                }

                if (revocations is not null)
                {
                    services.RemoveAll<ITokenRevocationStore>();
                    services.AddSingleton(revocations);
                }
            });
        });

    public static WebApplicationFactory<AccountsProgram> AccountsFactory(ITokenRevocationStore revocations) =>
        new WebApplicationFactory<AccountsProgram>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:SigningKey", SigningKey);
            b.ConfigureServices(services =>
            {
                services.RemoveAll<ITokenRevocationStore>();
                services.AddSingleton(revocations);
            });
        });

    public static async Task<HttpResponseMessage> RegisterAsync(HttpClient client, string email, string? tenant = null, string? ip = null, string password = Password)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/customers") { Content = JsonContent.Create(new RegisterRequest(email, password, tenant)) };
        WithIp(request, ip);
        return await client.SendAsync(request);
    }

    public static async Task<string> ConfirmationTokenAsync(HttpClient client, string email)
    {
        var messages = await client.GetFromJsonAsync<JsonElement>($"/dev/outbox?to={Uri.EscapeDataString(email.Trim().ToLowerInvariant())}");
        var body = messages.EnumerateArray().Last(m => m.GetProperty("kind").GetString() == "Confirmation").GetProperty("body").GetString()!;
        var start = body.IndexOf("?token=", StringComparison.Ordinal) + "?token=".Length;
        var end = body.IndexOfAny(['\n', '\r', ' '], start);
        return body[start..(end < 0 ? body.Length : end)];
    }

    public static Task<HttpResponseMessage> ConfirmRawAsync(HttpClient client, string? token, string? ip = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/customers/confirm") { Content = JsonContent.Create(new ConfirmEmailRequest(token!)) };
        WithIp(request, ip);
        return client.SendAsync(request);
    }

    public static async Task ConfirmAsync(HttpClient client, string email)
    {
        var response = await ConfirmRawAsync(client, await ConfirmationTokenAsync(client, email));
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    public static async Task RegisterConfirmedAsync(HttpClient client, string email, string? tenant = null, string? ip = null, string password = Password)
    {
        (await RegisterAsync(client, email, tenant, ip, password)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await ConfirmAsync(client, email);
    }

    public static Task<HttpResponseMessage> ResendRawAsync(HttpClient client, string email, string? ip = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/customers/confirmation") { Content = JsonContent.Create(new ResendConfirmationRequest(email)) };
        WithIp(request, ip);
        return client.SendAsync(request);
    }

    public static Task<HttpResponseMessage> RequestResetRawAsync(HttpClient client, string email, string? ip = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/customers/password-reset") { Content = JsonContent.Create(new PasswordResetRequest(email)) };
        WithIp(request, ip);
        return client.SendAsync(request);
    }

    public static Task<HttpResponseMessage> ResetRawAsync(HttpClient client, string? token, string newPassword, string? ip = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/customers/password-reset/confirm") { Content = JsonContent.Create(new ResetPasswordRequest(token!, newPassword)) };
        WithIp(request, ip);
        return client.SendAsync(request);
    }

    public static async Task<string> ResetTokenAsync(HttpClient client, string email)
    {
        var messages = await client.GetFromJsonAsync<JsonElement>($"/dev/outbox?to={Uri.EscapeDataString(email.Trim().ToLowerInvariant())}");
        var body = messages.EnumerateArray().Last(m => m.GetProperty("kind").GetString() == "PasswordReset").GetProperty("body").GetString()!;
        var start = body.IndexOf("?token=", StringComparison.Ordinal) + "?token=".Length;
        var end = body.IndexOfAny(['\n', '\r', ' '], start);
        return body[start..(end < 0 ? body.Length : end)];
    }

    public static async Task<HttpResponseMessage> LoginRawAsync(HttpClient client, string email, string password = Password, string? ip = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/sessions") { Content = JsonContent.Create(new LoginRequest(email, password)) };
        WithIp(request, ip);
        return await client.SendAsync(request);
    }

    public static Task<HttpResponseMessage> RefreshRawAsync(HttpClient client, string? refreshToken, string? ip = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/sessions/refresh") { Content = JsonContent.Create(new { refreshToken }) };
        WithIp(request, ip);
        return client.SendAsync(request);
    }

    public static async Task<SessionResponse> RefreshAsync(HttpClient client, string refreshToken)
    {
        var response = await RefreshRawAsync(client, refreshToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SessionResponse>())!;
    }

    public static async Task<SessionResponse> LoginAsync(HttpClient client, string email, string password = Password)
    {
        var response = await LoginRawAsync(client, email, password);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SessionResponse>())!;
    }

    public static HttpRequestMessage Authed(HttpMethod method, string url, string token)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    public static void WithIp(HttpRequestMessage request, string? ip)
    {
        if (ip is not null)
        {
            request.Headers.TryAddWithoutValidation(RemoteIpFilter.Header, ip);
        }
    }
}

internal sealed class TestClock : TimeProvider
{
    private long _offsetTicks;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

    public void Advance(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);
}
