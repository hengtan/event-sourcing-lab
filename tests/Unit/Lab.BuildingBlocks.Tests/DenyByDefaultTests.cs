using System.Net;
using System.Net.Http.Headers;
using Lab.Auth;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.BuildingBlocks.Tests;

/// <summary>
/// The shared service host denies by default: with authentication on, a route that forgot to ask for a policy still refuses an anonymous
/// caller, and only a route marked AllowAnonymous (health, the contract, JWKS, signed webhooks) answers without a token.
/// </summary>
public sealed class DenyByDefaultTests
{
    private static readonly AuthSettings Settings = new(new string('d', 48));

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(bool authOn)
    {
        var config = new Dictionary<string, string?> { ["RateLimit:Global:Permit"] = "100000" };
        if (authOn)
        {
            config["Auth:SigningKey"] = Settings.SigningKey;
        }

        var app = ServiceHost.Build(
            [],
            (_, _) => { },
            endpoints =>
            {
                endpoints.MapGet("/unmarked", () => Results.Ok("reached"));
                endpoints.MapGet("/open", () => Results.Ok("reached")).AllowAnonymous();
            },
            new HostOverrides(Config: config, WebHost: b => b.UseUrls("http://127.0.0.1:0")));
        await app.StartAsync();
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return (app, new HttpClient { BaseAddress = new Uri(url) });
    }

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
    public async Task With_authentication_off_nothing_is_enforced_so_tests_and_a_bare_dev_run_keep_working()
    {
        var (app, client) = await StartAsync(authOn: false);
        await using var _ = app;
        using var __ = client;

        (await client.SendAsync(Get("/unmarked"))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}
