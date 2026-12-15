using System.Net;
using System.Net.Http.Json;
using Lab.Bff;
using Lab.Identity.Host;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Bff.IntegrationTests;

public sealed class RealIdentityTests
{
    private const string Password = "a long enough password";

    private static async Task<(WebApplication App, string Url)> StartIdentityAsync(int loginPermit, Dictionary<string, string?>? extra = null)
    {
        var app = IdentityHost.Build([], new HostOverrides(
            Config: new Dictionary<string, string?>(extra ?? [])
            {
                ["Auth:SigningKey"] = "real-identity-integration-signing-key-0123456789",
                ["ASPNETCORE_ENVIRONMENT"] = "Development",
                ["Email:Provider"] = "fake",
                ["Email:DevOutbox"] = "true",
                ["RateLimit:Global:Permit"] = "100000",
                ["RateLimit:Confirm:Permit"] = "100000",
                ["RateLimit:Login:Permit"] = loginPermit.ToString(),
                ["RateLimit:Register:Permit"] = "100000",
                ["RateLimit:Refresh:Permit"] = "100000",
                ["Proxy:TrustedProxies:0"] = "127.0.0.1",
            },
            WebHost: b => b.UseUrls("http://127.0.0.1:0")));
        await app.StartAsync();
        return (app, app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
    }

    private static async Task ConfirmAsync(string identityUrl, string email)
    {
        using var direct = new HttpClient { BaseAddress = new Uri(identityUrl) };
        var messages = await direct.GetFromJsonAsync<System.Text.Json.JsonElement>($"/dev/outbox?to={Uri.EscapeDataString(email)}");
        var body = messages.EnumerateArray().Last(m => m.GetProperty("kind").GetString() == "Confirmation").GetProperty("body").GetString()!;
        var start = body.IndexOf("?token=", StringComparison.Ordinal) + "?token=".Length;
        var token = body[start..body.IndexOfAny(['\n', '\r', ' '], start)];
        (await direct.PostAsJsonAsync("/customers/confirm", new { token })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    private static async Task<RunningBff> StartBffAsync(string identityUrl)
    {
        await using var unused = await FakeUpstream.StartAsync();
        return await RunningBff.StartAsync(unused, new()
        {
            ["Bff:Upstreams:identity"] = identityUrl,
            ["Proxy:TrustedProxies:0"] = "127.0.0.1",
        });
    }

    [Fact]
    public async Task The_real_identity_accepts_what_the_bff_sends_and_logout_kills_both_tokens_there()
    {
        var (identity, url) = await StartIdentityAsync(100);
        await using var _ = identity;
        await using var bff = await StartBffAsync(url);
        using var browser = bff.Browser();
        (await browser.SendAsync("POST", "/api/identity/customers", new { email = "real@example.com", password = Password })).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await ConfirmAsync(url, "real@example.com");

        var login = await browser.LoginAsync("real@example.com");
        login.StatusCode.ShouldBe(HttpStatusCode.OK);
        var me = await browser.SendAsync("GET", "/api/identity/me");
        me.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await me.TextAsync()).ShouldContain("real@example.com");
        var held = (await bff.Services.GetRequiredService<ISessionStore>().GetAsync(browser.SessionId!, CancellationToken.None))!;

        (await browser.SendAsync("DELETE", "/bff/session")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        using var direct = new HttpClient { BaseAddress = new Uri(url) };
        using var withToken = new HttpRequestMessage(HttpMethod.Get, "/me");
        withToken.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", held.AccessToken);
        (await direct.SendAsync(withToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await direct.PostAsJsonAsync("/sessions/refresh", new { refreshToken = held.RefreshToken })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await browser.SendAsync("GET", "/api/identity/me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task With_es256_on_the_bff_flow_is_unchanged_and_the_held_token_names_its_kid()
    {
        var key = Lab.Auth.Es256KeyRing.Generate("bff-k1");
        var (identity, url) = await StartIdentityAsync(100, new()
        {
            [Lab.Auth.Es256KeyRing.KeysSetting] = $"bff-k1:{Lab.Auth.Es256KeyRing.ExportPkcs8(key)}",
        });
        await using var _ = identity;
        await using var bff = await StartBffAsync(url);
        using var browser = bff.Browser();
        (await browser.SendAsync("POST", "/api/identity/customers", new { email = "es256@example.com", password = Password })).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await ConfirmAsync(url, "es256@example.com");

        (await browser.LoginAsync("es256@example.com")).StatusCode.ShouldBe(HttpStatusCode.OK);
        var me = await browser.SendAsync("GET", "/api/identity/me");
        me.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await me.TextAsync()).ShouldContain("es256@example.com");
        var held = (await bff.Services.GetRequiredService<ISessionStore>().GetAsync(browser.SessionId!, CancellationToken.None))!;
        var jwt = new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(held.AccessToken);
        jwt.Alg.ShouldBe("ES256");
        jwt.Kid.ShouldBe("bff-k1");

        (await browser.SendAsync("DELETE", "/bff/session")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await browser.SendAsync("GET", "/api/identity/me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_password_reset_ends_the_browser_session_held_by_the_bff_at_its_next_call()
    {
        var (identity, url) = await StartIdentityAsync(100);
        await using var _ = identity;
        await using var bff = await StartBffAsync(url);
        using var browser = bff.Browser();
        (await browser.SendAsync("POST", "/api/identity/customers", new { email = "reset@example.com", password = Password })).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await ConfirmAsync(url, "reset@example.com");
        (await browser.LoginAsync("reset@example.com")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await browser.SendAsync("GET", "/api/identity/me")).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var direct = new HttpClient { BaseAddress = new Uri(url) };
        (await direct.PostAsJsonAsync("/customers/password-reset", new { email = "reset@example.com" })).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var messages = await direct.GetFromJsonAsync<System.Text.Json.JsonElement>("/dev/outbox?to=reset%40example.com");
        var body = messages.EnumerateArray().Last(m => m.GetProperty("kind").GetString() == "PasswordReset").GetProperty("body").GetString()!;
        var start = body.IndexOf("?token=", StringComparison.Ordinal) + "?token=".Length;
        var token = body[start..body.IndexOfAny(['\n', '\r', ' '], start)];
        (await direct.PostAsJsonAsync("/customers/password-reset/confirm", new { token, newPassword = "a brand new long password" })).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await browser.SendAsync("GET", "/api/identity/me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await bff.Services.GetRequiredService<ISessionStore>().GetAsync(browser.SessionId!, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task Identity_throttles_per_real_client_address_not_per_bff_address()
    {
        var (identity, url) = await StartIdentityAsync(3);
        await using var _ = identity;
        await using var bff = await StartBffAsync(url);
        using var attacker = bff.Browser();
        using var friend = bff.Browser();
        await attacker.SendAsync("POST", "/api/identity/customers", new { email = "friend@example.com", password = Password });
        await ConfirmAsync(url, "friend@example.com");

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
        {
            statuses.Add((await attacker.SendAsync("POST", "/bff/session", new { email = "friend@example.com", password = "not the password at all" }, r => r.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.7"))).StatusCode);
        }

        statuses.Take(3).ShouldAllBe(s => s == HttpStatusCode.Unauthorized);
        statuses.Skip(3).ShouldAllBe(s => s == HttpStatusCode.TooManyRequests);
        var other = await friend.SendAsync("POST", "/bff/session", new { email = "friend@example.com", password = Password }, r => r.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.20"));
        other.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Without_a_trusted_forwarder_everyone_would_share_one_budget_so_the_bff_must_be_listed_as_a_trusted_proxy()
    {
        var (identity, url) = await StartIdentityAsync(3);
        await using var _ = identity;
        await using var unused = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(unused, new() { ["Bff:Upstreams:identity"] = url });
        using var one = bff.Browser();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            statuses.Add((await one.SendAsync("POST", "/bff/session", new { email = "x@example.com", password = "not the password at all" }, r => r.Headers.TryAddWithoutValidation("X-Forwarded-For", $"198.51.100.{i}"))).StatusCode);
        }

        statuses.Last().ShouldBe(HttpStatusCode.TooManyRequests);
    }
}
