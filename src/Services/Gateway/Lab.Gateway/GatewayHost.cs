using Lab.Gateway.Strangler;
using Lab.Web;
using Yarp.ReverseProxy.Health;

namespace Lab.Gateway;

/// <summary>
/// The L7 gateway in front of the Accounts replicas. YARP picks a replica per request with PowerOfTwoChoices, probes
/// /health/ready on each one, ejects a replica after consecutive transport failures, retries what is safe to repeat on another
/// replica, and drains on shutdown. It is also the Strangler Fig facade that moves routes from the legacy monolith to the new
/// services one seam at a time. The why is in docs/GATEWAY.md and docs/STRANGLER-FIG.md.
/// </summary>
public static class GatewayHost
{
    public static WebApplication Build(string[] args, IReadOnlyDictionary<string, string?>? overrides = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        if (overrides is not null)
        {
            builder.Configuration.AddInMemoryCollection(overrides);
        }

        builder.Services.AddSingleton(GatewaySettings.From(builder.Configuration));
        builder.Services.AddLabTracing(builder.Configuration);
        builder.Services.AddShutdownDrain(builder.Configuration);
        builder.Services.AddSingleton<IPassiveHealthCheckPolicy, ConsecutiveFailuresPassivePolicy>();
        builder.Services.AddReverseProxy().LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));
        builder.Services.AddOptions<StranglerOptions>().Bind(builder.Configuration.GetSection(StranglerOptions.Section));
        builder.Services.AddSingleton<StranglerPlans>();
        builder.Services.AddSingleton<ShadowTraffic>();
        builder.Services.AddHttpClient(ShadowTraffic.ClientName);

        var app = builder.Build();
        app.Services.GetRequiredService<StranglerPlans>();
        app.UseMiddleware<StreamDrainMiddleware>();
        app.UseMiddleware<StranglerFacade>();
        app.UseRouting();
        app.MapHealthEndpoints();
        app.MapReverseProxy(proxy =>
        {
            proxy.UseMiddleware<ReplayOnTransportFailure>();
            proxy.UseSessionAffinity();
            proxy.UseLoadBalancing();
            proxy.UsePassiveHealthChecks();
        });
        return app;
    }
}
