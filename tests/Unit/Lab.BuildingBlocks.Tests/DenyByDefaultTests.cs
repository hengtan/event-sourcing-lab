using System.Net;
using System.Net.Http.Headers;
using Lab.Auth;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lab.BuildingBlocks.Tests;

/// <summary>
/// The shared service host denies by default: with authentication on, a route that forgot to ask for a policy still refuses an anonymous
/// caller, and only a route marked AllowAnonymous (health, the contract, JWKS, signed webhooks) answers without a token. A host with no
/// authentication configured fails closed the same way, refusing every caller, and runs open only in Development or when a test host
/// asks for it.
/// </summary>
public sealed class DenyByDefaultTests
{
    private const string EnvironmentKey = "ASPNETCORE_ENVIRONMENT";
    private const string RefusalNotice = "No authentication is configured";

    private static readonly AuthSettings Settings = new(new string('d', 48));

    private static readonly string[] Protected = ["/unmarked", "/customer", "/staff", "/tenant-admin"];

    private static Task<(WebApplication App, HttpClient Client)> StartAsync(bool authOn) =>
        StartAsync(authOn ? [("Auth:SigningKey", Settings.SigningKey)] : [(AuthExtensions.OpenWhenUnconfiguredSetting, "true")]);

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync((string Key, string? Value)[] settings, CapturingLoggerProvider? logs = null, string[]? args = null)
    {
        var config = new Dictionary<string, string?> { ["RateLimit:Global:Permit"] = "100000" };
        foreach (var (key, value) in settings)
        {
            config[key] = value;
        }

        var app = ServiceHost.Build(
            args ?? [],
            (_, _) => { },
            endpoints =>
            {
                endpoints.MapGet("/unmarked", () => Results.Ok("reached"));
                endpoints.MapGet("/customer", () => Results.Ok("reached")).RequireCustomer();
                endpoints.MapGet("/staff", () => Results.Ok("reached")).RequireStaff();
                endpoints.MapGet("/tenant-admin", () => Results.Ok("reached")).RequireTenantAdmin();
                endpoints.MapGet("/open", () => Results.Ok("reached")).AllowAnonymous();
            },
            new HostOverrides(
                Config: config,
                WebHost: b => b.UseUrls("http://127.0.0.1:0"),
                Services: logs is null ? null : s => s.AddLogging(l => l.AddProvider(logs))));
        await app.StartAsync();
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return (app, new HttpClient { BaseAddress = new Uri(url) });
    }

    private static (string Key, string? Value)[] Unconfigured(string? environment, params (string Key, string? Value)[] extra) =>
        environment is null ? extra : [(EnvironmentKey, environment), .. extra];

    private static HttpRequestMessage Get(string path, string? role = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (role is not null)
        {
            var token = new TokenIssuer(Settings, TimeProvider.System).Issue(Guid.NewGuid().ToString(), role, TimeSpan.FromMinutes(5), "default").Value;
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    [Fact]
    public async Task With_authentication_on_a_route_without_a_policy_refuses_an_anonymous_caller_and_admits_a_valid_token()
    {
        var (app, client) = await StartAsync(authOn: true);
        await using var _ = app;
        using var __ = client;

        (await client.SendAsync(Get("/unmarked"))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var admitted = await client.SendAsync(Get("/unmarked", LabRoles.Customer));
        admitted.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admitted.Content.ReadAsStringAsync()).ShouldContain("reached");
    }

    [Fact]
    public async Task A_path_that_matches_no_route_stays_a_404_so_absence_is_not_reported_as_401()
    {
        var (app, client) = await StartAsync(authOn: true);
        await using var _ = app;
        using var __ = client;

        (await client.SendAsync(Get("/no-such-route"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_method_the_route_does_not_serve_stays_a_405_so_an_anonymous_caller_learns_the_method_not_a_401()
    {
        var (app, client) = await StartAsync(authOn: true);
        await using var _ = app;
        using var __ = client;

        foreach (var method in new[] { HttpMethod.Trace, HttpMethod.Delete, HttpMethod.Post })
        {
            var refused = await client.SendAsync(new HttpRequestMessage(method, "/unmarked"));
            refused.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed, $"{method} /unmarked");
            refused.Content.Headers.Allow.ShouldContain("GET");
        }
    }

    [Fact]
    public async Task With_authentication_on_only_the_routes_marked_anonymous_answer_without_a_token()
    {
        var (app, client) = await StartAsync(authOn: true);
        await using var _ = app;
        using var __ = client;

        (await client.SendAsync(Get("/open"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.SendAsync(Get("/health"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.SendAsync(Get(ShutdownDrainExtensions.ReadyPath))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.SendAsync(Get("/openapi/v1.json"))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_test_host_that_asks_to_run_open_enforces_nothing_outside_Development()
    {
        var (app, client) = await StartAsync(authOn: false);
        await using var _ = app;
        using var __ = client;

        foreach (var path in Protected)
        {
            (await client.SendAsync(Get(path))).StatusCode.ShouldBe(HttpStatusCode.OK, path);
        }
    }

    [Fact]
    public async Task In_Development_a_host_with_no_authentication_configured_runs_open_for_a_bare_dev_run()
    {
        var (app, client) = await StartAsync(Unconfigured("Development"));
        await using var _ = app;
        using var __ = client;

        foreach (var path in Protected)
        {
            (await client.SendAsync(Get(path))).StatusCode.ShouldBe(HttpStatusCode.OK, path);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task With_no_authentication_configured_a_host_outside_Development_refuses_every_caller_on_every_route_that_is_not_anonymous(string? environment)
    {
        var (app, client) = await StartAsync(Unconfigured(environment));
        await using var _ = app;
        using var __ = client;

        foreach (var path in Protected)
        {
            foreach (var role in new[] { null, LabRoles.Customer, LabRoles.Service, LabRoles.Operator, LabRoles.Admin })
            {
                var refused = await client.SendAsync(Get(path, role));
                refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"{path} as {role ?? "anonymous"}");
                refused.Headers.WwwAuthenticate.ShouldContain(challenge => challenge.Scheme == AuthExtensions.Scheme, $"{path} as {role ?? "anonymous"}");
                (await refused.Content.ReadAsStringAsync()).ShouldNotContain("reached");
            }
        }
    }

    [Fact]
    public async Task With_no_authentication_configured_the_anonymous_routes_and_the_routing_answers_stay_as_they_are()
    {
        var (app, client) = await StartAsync(Unconfigured("Production"));
        await using var _ = app;
        using var __ = client;

        (await client.SendAsync(Get("/open"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.SendAsync(Get("/health"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.SendAsync(Get(ShutdownDrainExtensions.ReadyPath))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.SendAsync(Get("/openapi/v1.json"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.SendAsync(Get("/no-such-route"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var wrongMethod = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/unmarked"));
        wrongMethod.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        wrongMethod.Content.Headers.Allow.ShouldContain("GET");
    }

    [Theory]
    [InlineData(EnvironmentKey, "Development")]
    [InlineData(AuthExtensions.OpenWhenUnconfiguredSetting, "true")]
    public async Task Neither_Development_nor_the_open_setting_weakens_a_host_that_has_authentication_configured(string key, string value)
    {
        var (app, client) = await StartAsync([("Auth:SigningKey", Settings.SigningKey), (key, value)]);
        await using var _ = app;
        using var __ = client;

        foreach (var path in Protected)
        {
            (await client.SendAsync(Get(path))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized, path);
        }

        (await client.SendAsync(Get("/staff", LabRoles.Customer))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.SendAsync(Get("/staff", LabRoles.Operator))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(null, null, false, false)]
    [InlineData(null, "Production", false, false)]
    [InlineData(null, "Staging", false, false)]
    [InlineData(null, "Development", false, true)]
    [InlineData(null, "development", false, true)]
    [InlineData(null, "Production", true, true)]
    [InlineData("Auth:SigningKey", "Development", false, false)]
    [InlineData("Auth:SigningKey", "Production", true, false)]
    [InlineData("Auth:Authority", "Development", true, false)]
    [InlineData(AuthExtensions.JwksUrlSetting, "Development", true, false)]
    [InlineData(Es256KeyRing.KeysSetting, "Development", true, false)]
    public void A_host_may_run_open_only_with_no_authentication_configured_and_only_in_Development_or_when_asked(string? configured, string? environment, bool asked, bool open)
    {
        var settings = new Dictionary<string, string?>();
        if (configured is not null)
        {
            settings[configured] = "set";
        }

        if (environment is not null)
        {
            settings[EnvironmentKey] = environment;
        }

        if (asked)
        {
            settings[AuthExtensions.OpenWhenUnconfiguredSetting] = "true";
        }

        new ConfigurationBuilder().AddInMemoryCollection(settings).Build().RunsOpen().ShouldBe(open);
    }

    [Theory]
    [InlineData("Development", null, null, true)]
    [InlineData(null, "Development", null, true)]
    [InlineData(null, null, "Development", true)]
    [InlineData("Development", "Development", "development", true)]
    [InlineData("Development", null, "Production", false)]
    [InlineData("Development", "Production", null, false)]
    [InlineData("Production", null, "Development", false)]
    [InlineData(null, "Staging", "Development", false)]
    [InlineData("Development", "Development", "Production", false)]
    public void A_host_counts_as_Development_only_when_no_environment_key_names_anything_else(string? aspNetCore, string? dotNet, string? host, bool open)
    {
        var settings = new Dictionary<string, string?>
        {
            [EnvironmentKey] = aspNetCore,
            ["DOTNET_ENVIRONMENT"] = dotNet,
            ["environment"] = host,
        };

        new ConfigurationBuilder().AddInMemoryCollection(settings).Build().RunsOpen().ShouldBe(open);
    }

    [Fact]
    public async Task A_host_told_Production_on_the_command_line_refuses_every_caller_even_when_the_variable_says_Development()
    {
        var (app, client) = await StartAsync(Unconfigured("Development"), args: ["--environment", "Production"]);
        await using var _ = app;
        using var __ = client;

        app.Environment.EnvironmentName.ShouldBe("Production");
        foreach (var path in Protected)
        {
            (await client.SendAsync(Get(path))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized, path);
        }
    }

    [Fact]
    public async Task A_host_that_refuses_every_caller_says_why_once_at_startup_and_the_others_stay_silent()
    {
        async Task<int> NoticesAsync(params (string Key, string? Value)[] settings)
        {
            var logs = new CapturingLoggerProvider();
            var (app, client) = await StartAsync(settings, logs);
            await using var _ = app;
            using var __ = client;
            (await client.SendAsync(Get("/unmarked"))).StatusCode.ShouldNotBe(HttpStatusCode.InternalServerError);
            return logs.Logs.Count(l => l.Level == LogLevel.Information && l.Message.Contains(RefusalNotice, StringComparison.Ordinal) && l.Message.Contains("Auth:SigningKey", StringComparison.Ordinal));
        }

        (await NoticesAsync(Unconfigured("Production"))).ShouldBe(1);
        (await NoticesAsync(Unconfigured("Development"))).ShouldBe(0);
        (await NoticesAsync(Unconfigured("Production", (AuthExtensions.OpenWhenUnconfiguredSetting, "true")))).ShouldBe(0);
        (await NoticesAsync(("Auth:SigningKey", Settings.SigningKey), (EnvironmentKey, "Production"))).ShouldBe(0);
    }
}
