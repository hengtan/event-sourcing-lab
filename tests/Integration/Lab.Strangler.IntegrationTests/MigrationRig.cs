using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Lab.LegacyMonolith;
using Lab.Movements;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Strangler.IntegrationTests;

/// <summary>
/// The legacy monolith, the Movements service and the real gateway, each a real host on its own free port. Every stack gets a seam
/// name of its own, so the metrics one test reads are never written by another.
/// </summary>
public sealed class MigrationRig : IAsyncDisposable
{
    public const string MigrationKey = "test-migration-key";
    private const string LegacyKey = "test-legacy-key";
    private readonly List<WebApplication> _running = [];

    private MigrationRig(string seam) => Seam = seam;

    public string Seam { get; }

    public WebApplication Legacy { get; private set; } = null!;

    public WebApplication Movements { get; private set; } = null!;

    public WebApplication Gateway { get; private set; } = null!;

    public HttpClient Client { get; private set; } = null!;

    public HttpClient LegacyDirect { get; private set; } = null!;

    public HttpClient MovementsDirect { get; private set; } = null!;

    public LegacyDatabase Db => Legacy.Services.GetRequiredService<LegacyDatabase>();

    public static async Task<MigrationRig> StartAsync(string stage, bool writeBack = true, IDictionary<string, string?>? seam = null)
    {
        var stack = new MigrationRig("movements-" + Guid.NewGuid().ToString("N")[..8]);
        stack.Legacy = await stack.RunAsync(LegacyHost.Build([], new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Default"] = "Warning",
            ["Legacy:ApiKey"] = LegacyKey,
            ["Legacy:SeedDemo"] = "true",
        }));
        var legacyAddress = Address(stack.Legacy);
        stack.Movements = await stack.RunAsync(MovementsHost.Build([], new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Default"] = "Warning",
            ["Legacy:BaseAddress"] = legacyAddress,
            ["Legacy:ApiKey"] = LegacyKey,
            ["Legacy:WriteBack"] = writeBack ? "true" : "false",
            ["Legacy:TimeoutMs"] = "1000",
            ["Migration:ApiKey"] = MigrationKey,
        }));

        var config = GatewayConfig(stack.Seam, stage, legacyAddress, Address(stack.Movements));
        foreach (var (key, value) in seam ?? new Dictionary<string, string?>())
        {
            config[$"Strangler:Seams:{stack.Seam}:{key}"] = value;
        }

        stack.Gateway = await stack.RunAsync(Lab.Gateway.GatewayHost.Build([], config));
        stack.Client = ClientFor(stack.Gateway);
        stack.LegacyDirect = ClientFor(stack.Legacy);
        stack.MovementsDirect = ClientFor(stack.Movements);
        return stack;
    }

    public static Dictionary<string, string?> GatewayConfig(string seam, string stage, string legacy, string modern)
    {
        const string proxy = "ReverseProxy:";
        var config = new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Default"] = "Warning",
            ["Logging:LogLevel:Yarp"] = "Critical",
            ["Shutdown:DrainSeconds"] = "0",
            ["Shutdown:GraceSeconds"] = "5",
            [$"Strangler:Seams:{seam}:Stage"] = stage,
            [$"Strangler:Seams:{seam}:Routes:0"] = "GET /accounts/{accountId}/statement",
            [$"Strangler:Seams:{seam}:Routes:1"] = "GET /accounts/{accountId}/transfers",
            [$"Strangler:Seams:{seam}:Routes:2"] = "POST /transfers",
            [proxy + "Clusters:accounts:Destinations:a1:Address"] = legacy,
            [proxy + "Clusters:accounts:HealthCheck:Active:Enabled"] = "false",
            [proxy + "Clusters:legacy:Destinations:l1:Address"] = legacy,
            [proxy + "Clusters:modern:Destinations:m1:Address"] = modern,
        };
        foreach (var (route, cluster) in new[] { ("strangler-legacy", "legacy"), ("strangler-modern", "modern") })
        {
            config[$"{proxy}Routes:{route}:ClusterId"] = cluster;
            config[$"{proxy}Routes:{route}:Order"] = "-10";
            config[$"{proxy}Routes:{route}:Match:Path"] = "{**catch-all}";
            config[$"{proxy}Routes:{route}:Match:Headers:0:Name"] = "X-Strangler-Target";
            config[$"{proxy}Routes:{route}:Match:Headers:0:Values:0"] = cluster;
            config[$"{proxy}Routes:{route}:Match:Headers:0:Mode"] = "ExactHeader";
            config[$"{proxy}Routes:{route}:Transforms:0:RequestHeaderRemove"] = "X-Strangler-Target";
        }

        return config;
    }

    public async Task ImportAsync(string tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/migration/tenants/{tenant}/import");
        request.Headers.Add(MovementsHost.MigrationKeyHeader, MigrationKey);
        using var response = await MovementsDirect.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    public void Reconfigure(string key, string? value)
    {
        Gateway.Configuration[$"Strangler:Seams:{Seam}:{key}"] = value;
        ((IConfigurationRoot)Gateway.Configuration).Reload();
    }

    public Task StopLegacyAsync() => Legacy.StopAsync();

    public static async Task<(HttpResponseMessage Response, JsonNode? Body)> GetAsync(HttpClient client, string tenant, string path, string? forcedTarget = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Tenant-Id", tenant);
        if (forcedTarget is not null)
        {
            request.Headers.Add("X-Strangler-Target", forcedTarget);
        }

        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    public static async Task<(HttpResponseMessage Response, JsonNode? Body)> TransferAsync(HttpClient client, string tenant, string key, string from, string to, string amount)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/transfers")
        {
            Content = JsonContent.Create(new { from, to, amount, description = "ALUGUEL" }),
        };
        request.Headers.Add("X-Tenant-Id", tenant);
        request.Headers.Add("Idempotency-Key", key);
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    public static string ServedBy(HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-Served-By", out var values) ? values.Single() : "none";

    public async ValueTask DisposeAsync()
    {
        foreach (var client in new[] { Client, LegacyDirect, MovementsDirect })
        {
            client?.Dispose();
        }

        foreach (var app in Enumerable.Reverse(_running))
        {
            try
            {
                await app.StopAsync();
            }
            catch (ObjectDisposedException)
            {
            }

            await app.DisposeAsync();
        }
    }

    private static string Address(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

    private static HttpClient ClientFor(WebApplication app) => new() { BaseAddress = new Uri(Address(app)), Timeout = TimeSpan.FromSeconds(15) };

    private async Task<WebApplication> RunAsync(WebApplication app)
    {
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        _running.Add(app);
        return app;
    }
}
