extern alias accounts;

using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Auth;
using Lab.Identity.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

    public static WebApplicationFactory<Program> IdentityFactory(
        Dictionary<string, string?>? config = null, ITokenRevocationStore? revocations = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:SigningKey", SigningKey);
            b.UseSetting("RateLimit:Global:Permit", "100000");
            b.UseSetting("RateLimit:Login:Permit", "100000");
            b.UseSetting("RateLimit:Register:Permit", "100000");
            foreach (var (key, value) in config ?? [])
            {
                b.UseSetting(key, value);
            }

            b.ConfigureServices(services =>
            {
                services.AddTransient<IStartupFilter, RemoteIpFilter>();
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

    public static async Task<HttpResponseMessage> LoginRawAsync(HttpClient client, string email, string password = Password, string? ip = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/sessions") { Content = JsonContent.Create(new LoginRequest(email, password)) };
        WithIp(request, ip);
        return await client.SendAsync(request);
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
