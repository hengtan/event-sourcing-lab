using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace Lab.Web;

public sealed record DrainSettings(TimeSpan Delay, TimeSpan Grace)
{
    public const string DelayKey = "Shutdown:DrainSeconds";
    public const string GraceKey = "Shutdown:GraceSeconds";

    public static DrainSettings From(IConfiguration configuration) =>
        new(
            TimeSpan.FromSeconds(Math.Max(0, configuration.GetValue(DelayKey, 0.0))),
            TimeSpan.FromSeconds(Math.Max(1, configuration.GetValue(GraceKey, 30.0))));
}

/// <summary>
/// Shutdown in two steps. First the process reports not ready while it keeps serving, for Shutdown:DrainSeconds, so a balancer
/// in front stops sending it new work. Then open streams are told to end, and the server stops accepting and waits, up to
/// Shutdown:GraceSeconds, for the requests still running.
/// </summary>
public sealed class ShutdownDrain : IDisposable
{
    private readonly CancellationTokenSource _draining = new();
    private readonly CancellationTokenSource _closing = new();

    public bool IsDraining => _draining.IsCancellationRequested;

    public CancellationToken Draining => _draining.Token;

    public CancellationToken StreamsClosing => _closing.Token;

    public void BeginDraining() => Cancel(_draining);

    public void CloseStreams()
    {
        Cancel(_draining);
        Cancel(_closing);
    }

    public void Dispose()
    {
        _draining.Dispose();
        _closing.Dispose();
    }

    private static void Cancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}

public sealed class ShutdownDrainService(ShutdownDrain drain, DrainSettings settings, TimeProvider clock) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        drain.BeginDraining();
        try
        {
            if (settings.Delay > TimeSpan.Zero)
            {
                await Task.Delay(settings.Delay, clock, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            drain.CloseStreams();
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class ReadinessCheck(ShutdownDrain drain) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(drain.IsDraining ? HealthCheckResult.Unhealthy("draining") : HealthCheckResult.Healthy());
}

public static class ShutdownDrainExtensions
{
    public const string ReadyTag = "ready";
    public const string ReadyPath = "/health/ready";

    public static IServiceCollection AddShutdownDrain(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = DrainSettings.From(configuration);
        services.AddSingleton(settings);
        services.AddSingleton<ShutdownDrain>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddHostedService<ShutdownDrainService>();
        services.Configure<HostOptions>(o => o.ShutdownTimeout = settings.Delay + settings.Grace);
        services.AddHealthChecks().AddCheck<ReadinessCheck>("drain", tags: [ReadyTag]);
        return services;
    }

    public static IEndpointRouteBuilder MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = c => !c.Tags.Contains(ReadyTag) }).WithName("health").WithTags("Ops").AllowAnonymous();
        app.MapHealthChecks(ReadyPath, new HealthCheckOptions { Predicate = c => c.Tags.Contains(ReadyTag) }).WithName("ready").WithTags("Ops").AllowAnonymous();
        return app;
    }
}
