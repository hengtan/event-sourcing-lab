using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy;

using Yarp.ReverseProxy.Model;

namespace Lab.Gateway.IntegrationTests;

/// <summary>The real gateway host on a real port, pointed at the given replicas as a1, a2, a3 and so on.</summary>
public sealed class Gateway : IAsyncDisposable
{
    private const string Cluster = "ReverseProxy:Clusters:accounts:";
    private readonly WebApplication _app;
    private bool _stopped;

    private Gateway(WebApplication app, HttpClient client)
    {
        _app = app;
        Client = client;
    }

    public HttpClient Client { get; }

    public static async Task<Gateway> StartAsync(IReadOnlyList<Replica> replicas, IDictionary<string, string?>? extra = null)
    {
        var config = new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Default"] = "Warning",
            ["Logging:LogLevel:Yarp"] = "Critical",
            ["Shutdown:DrainSeconds"] = "0",
            ["Shutdown:GraceSeconds"] = "10",
            [Cluster + "HealthCheck:Active:Interval"] = "00:00:00.100",
            [Cluster + "HealthCheck:Active:Timeout"] = "00:00:01",
            [Cluster + "HealthCheck:Passive:ReactivationPeriod"] = "00:00:30",
        };
        for (var i = 0; i < replicas.Count; i++)
        {
            config[$"{Cluster}Destinations:a{i + 1}:Address"] = replicas[i].Address;
        }

        foreach (var (key, value) in extra ?? new Dictionary<string, string?>())
        {
            config[key] = value;
        }

        var app = GatewayHost.Build([], config);
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) };
        return new Gateway(app, client);
    }

    public DestinationHealth Active(int replica) => Destination(replica).Health.Active;

    public DestinationHealth Passive(int replica) => Destination(replica).Health.Passive;

    public static async Task Until(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for: {what}");
            }

            await Task.Delay(25);
        }
    }

    public Task StopAsync()
    {
        _stopped = true;
        return _app.StopAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        if (!_stopped)
        {
            await _app.StopAsync();
        }

        await _app.DisposeAsync();
    }

    private DestinationState Destination(int replica)
    {
        var lookup = _app.Services.GetRequiredService<IProxyStateLookup>();
        lookup.TryGetCluster("accounts", out var cluster).ShouldBeTrue();
        return cluster!.Destinations[$"a{replica}"];
    }
}
