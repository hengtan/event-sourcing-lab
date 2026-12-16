extern alias accounts;
extern alias agenttools;
extern alias ledger;

using System.Collections.Concurrent;
using Lab.Antifraud.Host;
using Lab.Auth;
using Lab.Bff.Host;
using Lab.Identity.Host;
using Lab.Inventory.Host;
using Lab.Invoices.Host;
using Lab.Notifications.Host;
using Lab.Orders.Host;
using Lab.Payments.Host;
using Lab.Transfers.Host;
using Lab.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lab.ArchitectureTests;

/// <summary>
/// Deny by default, proven from the routing table. Every host built on the shared web stack (<c>AddLabWeb</c> or <c>AddLabAuth</c>) is booted
/// with authentication on, every endpoint it maps is read from its <see cref="EndpointDataSource"/>, and each one must either carry an
/// authorization policy or be anonymous on purpose and listed in <see cref="ReviewedAnonymous"/> with the reason. The fallback policy refuses a
/// forgotten route at run time; this rule refuses it at build time, before it ships. The same hosts are also booted with no authentication
/// configured, outside Development: none of them may run open by omission, so each one either keeps the same policies or does not start.
/// </summary>
public sealed class EndpointAuthorizationRules
{
    private const string SigningKey = "architecture-rules-signing-key-0123456789abcdef";

    private static readonly string[] Probes = ["ANY /health", "ANY /health/ready", "GET /openapi/{documentName}.json"];

    /// <summary>
    /// The only routes a caller reaches without a bearer token, each with why. A new entry here is a security review, not a convenience.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> ReviewedAnonymous = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["identity GET /.well-known/jwks.json"] = "public keys that verify ES256 tokens",
        ["identity POST /customers"] = "sign-up, rate limited per IP",
        ["identity POST /customers/confirm"] = "e-mail confirmation with a single-use token",
        ["identity POST /customers/confirmation"] = "resend of the confirmation e-mail, rate limited",
        ["identity POST /customers/password-reset"] = "password reset request, same answer for known and unknown e-mails",
        ["identity POST /customers/password-reset/confirm"] = "password reset with a single-use token",
        ["identity POST /sessions"] = "login",
        ["identity POST /sessions/refresh"] = "refresh, the refresh token is the credential",
        ["identity GET /banks"] = "public list of banks shown on the sign-up page",
        ["identity GET /dev/outbox"] = "fake e-mail outbox, mapped only outside Production with Email:DevOutbox=true",
        ["identity DELETE /dev/outbox"] = "fake e-mail outbox, mapped only outside Production with Email:DevOutbox=true",
        ["accounts GET /admin/reconciliation"] = "guarded by X-Admin-Key in the handler, not by a bearer token",
        ["accounts POST /admin/projections/{name}/rebuild"] = "guarded by X-Admin-Key in the handler, not by a bearer token",
        ["ledger POST /webhooks/bank"] = "bank webhook, the HMAC signature is the credential",
        ["ledger POST /webhooks/bank/{provider}"] = "provider webhook, the provider signature is the credential",
        ["agenttools GET /health"] = "liveness probe of the agent tools, which do not use the shared web stack",
        ["agenttools POST /mcp"] = "MCP endpoint, the handler validates the scoped agent token and audits every refusal",
        ["bff POST /bff/session"] = "browser login, the BFF answers with its own session cookie",
        ["bff GET /bff/session"] = "the BFF resolves its own session cookie",
        ["bff DELETE /bff/session"] = "the BFF resolves its own session cookie",
        ["bff DELETE,GET,HEAD,OPTIONS,PATCH,POST,PUT,TRACE /api/{service}/{**path}"] =
            "the BFF resolves its session cookie and forwards the bearer token, so each service behind it enforces its own policy",
    };

    public static TheoryData<string> Hosts() =>
        ["accounts", "ledger", "agenttools", "identity", "transfers", "orders", "inventory", "payments", "invoices", "notifications", "antifraud", "bff"];

    /// <summary>Identity and the agent tools are missing on purpose: without a signing key they do not start at all.</summary>
    public static TheoryData<string> HostsThatStartWithoutAKey() =>
        ["accounts", "ledger", "transfers", "orders", "inventory", "payments", "invoices", "notifications", "antifraud", "bff"];

    private static readonly ConcurrentDictionary<(string Host, bool Signed), Lazy<Task<HostSnapshot>>> Snapshots = new();

    private sealed record Route(string Key, bool Anonymous, bool Authorized);

    private sealed record HostSnapshot(IReadOnlyList<Route> Routes, AuthorizationPolicy? Fallback, IReadOnlyDictionary<string, AuthorizationPolicy?> Policies);

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task Every_route_asks_for_a_policy_or_is_a_reviewed_anonymous_route(string host)
    {
        var snapshot = await SnapshotAsync(host);
        snapshot.Routes.Count.ShouldBeGreaterThan(Probes.Length, $"{host} mapped no routes of its own; the walk is not seeing the host.");

        var unmarked = snapshot.Routes.Where(r => !r.Anonymous && !r.Authorized).Select(r => r.Key).ToList();
        var unreviewed = snapshot.Routes.Where(r => r.Anonymous && !IsReviewed(r.Key)).Select(r => r.Key).ToList();

        unmarked.ShouldBeEmpty($"These routes on {host} have no authorization metadata. Add RequireCustomer, RequireStaff or RequireTenantAdmin.");
        unreviewed.ShouldBeEmpty($"These routes on {host} are anonymous without a review. Protect them or add them to ReviewedAnonymous with the reason.");
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task Every_reviewed_anonymous_route_still_exists_and_is_still_anonymous(string host)
    {
        var snapshot = await SnapshotAsync(host);
        var anonymous = snapshot.Routes.Where(r => r.Anonymous).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        var stale = ReviewedAnonymous.Keys.Where(k => k.StartsWith(host + " ", StringComparison.Ordinal) && !anonymous.Contains(k)).ToList();
        stale.ShouldBeEmpty($"These allowlist entries for {host} match no anonymous route. Remove them so the list stays short and true.");
        foreach (var probe in host == "agenttools" ? [] : Probes)
        {
            anonymous.ShouldContain($"{host} {probe}", $"{host} must keep {probe} reachable for the orchestrator.");
        }
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task With_authentication_on_the_fallback_policy_refuses_an_anonymous_caller(string host)
    {
        var fallback = (await SnapshotAsync(host)).Fallback;
        fallback.ShouldNotBeNull($"{host} has no fallback policy, so a route without metadata would be open.");
        fallback.Requirements.OfType<DenyAnonymousAuthorizationRequirement>().ShouldNotBeEmpty();
        fallback.AuthenticationSchemes.ShouldContain(AuthExtensions.Scheme);
    }

    [Theory]
    [MemberData(nameof(HostsThatStartWithoutAKey))]
    public async Task With_no_authentication_configured_outside_Development_the_host_keeps_every_policy_closed(string host)
    {
        var snapshot = await SnapshotAsync(host, signed: false);
        snapshot.Routes.Count.ShouldBeGreaterThan(Probes.Length, $"{host} mapped no routes of its own; the walk is not seeing the host.");

        snapshot.Fallback.ShouldNotBeNull($"{host} started without authentication and has no fallback policy, so a route without metadata would be open.");
        snapshot.Fallback.Requirements.OfType<DenyAnonymousAuthorizationRequirement>().ShouldNotBeEmpty();
        foreach (var (name, policy) in snapshot.Policies)
        {
            policy.ShouldNotBeNull($"{host} has no {name} policy.");
            policy.Requirements.OfType<DenyAnonymousAuthorizationRequirement>()
                .ShouldNotBeEmpty($"{host} started without authentication and its {name} policy admits any caller.");
        }
    }

    [Fact]
    public void Identity_and_the_agent_tools_do_not_start_without_a_signing_key()
    {
        Should.Throw<InvalidOperationException>(() => IdentityHost.Build([], Overrides(signed: false))).Message.ShouldContain("Auth:SigningKey");

        using var factory = new WebApplicationFactory<agenttools::Program>();
        using var unsigned = factory.WithWebHostBuilder(b =>
        {
            foreach (var (key, value) in Config(signed: false))
            {
                b.UseSetting(key, value);
            }
        });
        Should.Throw<InvalidOperationException>(() => unsigned.Services).Message.ShouldContain("Auth:SigningKey");
    }

    /// <summary>
    /// Running open takes Development or the explicit test setting, so no file that deploys or starts the lab may name either one. A host
    /// opened by a compose file, a manifest or a script would pass every other rule in this class.
    /// </summary>
    [Fact]
    public void No_file_that_deploys_or_starts_the_lab_asks_a_host_to_run_open()
    {
        var root = RepositoryRoot();
        var data = $"{Path.DirectorySeparatorChar}data{Path.DirectorySeparatorChar}";
        var files = new[] { "infra", "deploy", ".github", "scripts" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), "*", SearchOption.AllDirectories))
            .Where(file => !file.Contains(data, StringComparison.Ordinal))
            .Append(Path.Combine(root, ".env.example"))
            .ToList();
        files.ShouldContain(Path.Combine(root, "infra", "docker-compose.yml"));
        files.ShouldContain(Path.Combine(root, "deploy", "vps", "docker-compose.yml"));
        files.ShouldContain(Path.Combine(root, "deploy", "k8s", "ledger.yaml"));

        var offenders = files
            .SelectMany(file => File.ReadLines(file).Where(OpensAHost).Select(line => $"{Path.GetRelativePath(root, file)}: {line.Trim()}"))
            .ToList();

        offenders.ShouldBeEmpty("These lines would start a host with every policy admitting any caller. Configure authentication instead.");
    }

    private static bool OpensAHost(string line) =>
        line.Contains("OpenWhenUnconfigured", StringComparison.OrdinalIgnoreCase)
        || (line.Contains("_ENVIRONMENT", StringComparison.OrdinalIgnoreCase) && line.Contains("Development", StringComparison.OrdinalIgnoreCase));

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EventSourcingLab.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("EventSourcingLab.sln was not found above the test binaries.");
    }

    private static bool IsReviewed(string key) =>
        ReviewedAnonymous.ContainsKey(key) || Probes.Any(p => key.EndsWith(" " + p, StringComparison.Ordinal) && key.Split(' ').Length == 3);

    private static Task<HostSnapshot> SnapshotAsync(string host, bool signed = true) =>
        Snapshots.GetOrAdd((host, signed), k => new Lazy<Task<HostSnapshot>>(() => BootAsync(k.Host, k.Signed))).Value;

    private static Dictionary<string, string?> Config(bool signed, params (string Key, string? Value)[] extra)
    {
        var config = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Privacy:MasterKey"] = Convert.ToBase64String(new byte[32]),
            ["ASPNETCORE_ENVIRONMENT"] = signed ? "Development" : "Production",
        };
        if (signed)
        {
            config["Auth:SigningKey"] = SigningKey;
        }

        foreach (var (key, value) in extra)
        {
            config[key] = value;
        }

        return config;
    }

    private static async Task<HostSnapshot> BootAsync(string host, bool signed) =>
        host switch
        {
            "accounts" => await FromFactoryAsync(host, new WebApplicationFactory<accounts::Program>(), signed),
            "ledger" => await FromFactoryAsync(host, new WebApplicationFactory<ledger::Program>(), signed),
            "agenttools" => await FromFactoryAsync(host, new WebApplicationFactory<agenttools::Program>(), signed),
            "identity" => await FromAppAsync(host, IdentityHost.Build([], Overrides(
                signed,
                (Es256KeyRing.KeysSetting, $"a1:{Es256KeyRing.ExportPkcs8(Es256KeyRing.Generate("a1"))}"),
                ("Email:Provider", "fake"),
                ("Email:DevOutbox", "true")))),
            "transfers" => await FromAppAsync(host, TransfersService.Build([], Overrides(signed))),
            "orders" => await FromAppAsync(host, OrdersService.Build([], Overrides(signed))),
            "inventory" => await FromAppAsync(host, InventoryService.Build([], Overrides(signed))),
            "payments" => await FromAppAsync(host, PaymentsService.Build([], Overrides(signed))),
            "invoices" => await FromAppAsync(host, InvoicesService.Build([], Overrides(signed))),
            "notifications" => await FromAppAsync(host, NotificationsService.Build([], Overrides(signed))),
            "antifraud" => await FromAppAsync(host, AntifraudService.Build([], Overrides(signed))),
            "bff" => await FromAppAsync(host, BffHost.Build([], Overrides(signed, (BffHost.SessionKeyKey, "architecture-rules-session-key-0123456789")))),
            _ => throw new ArgumentOutOfRangeException(nameof(host), host, "unknown host"),
        };

    private static HostOverrides Overrides(bool signed, params (string Key, string? Value)[] extra) =>
        new(Config: Config(signed, extra));

    private static HostSnapshot Snapshot(string host, IEnumerable<Endpoint> routes, IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<AuthorizationOptions>>().Value;
        var policies = new[] { LabPolicies.Authenticated, LabPolicies.Staff, LabPolicies.TenantAdmin }.ToDictionary(name => name, options.GetPolicy, StringComparer.Ordinal);
        return new HostSnapshot(Describe(host, routes), options.FallbackPolicy, policies);
    }

    private static async Task<HostSnapshot> FromAppAsync(string host, WebApplication app)
    {
        await using (app)
        {
            var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).ToList();
            return Snapshot(host, routes, app.Services);
        }
    }

    private static async Task<HostSnapshot> FromFactoryAsync<TEntry>(string host, WebApplicationFactory<TEntry> factory, bool signed) where TEntry : class
    {
        await using var configured = factory.WithWebHostBuilder(b =>
        {
            foreach (var (key, value) in Config(signed))
            {
                b.UseSetting(key, value);
            }
        });
        var routes = configured.Services.GetRequiredService<EndpointDataSource>().Endpoints.ToList();
        var snapshot = Snapshot(host, routes, configured.Services);
        await factory.DisposeAsync();
        return snapshot;
    }

    private static List<Route> Describe(string host, IEnumerable<Endpoint> endpoints) =>
        endpoints.OfType<RouteEndpoint>()
            .Select(e =>
            {
                IEnumerable<string> methods = e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Order(StringComparer.Ordinal) ?? (IEnumerable<string>)["ANY"];
                var pattern = "/" + (e.RoutePattern.RawText ?? string.Empty).TrimStart('/');
                return new Route(
                    $"{host} {string.Join(',', methods)} {pattern}",
                    e.Metadata.GetMetadata<IAllowAnonymous>() is not null,
                    e.Metadata.GetOrderedMetadata<IAuthorizeData>().Count > 0 || e.Metadata.GetOrderedMetadata<AuthorizationPolicy>().Count > 0);
            })
            .DistinctBy(r => r.Key)
            .ToList();
}
