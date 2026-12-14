using Lab.EventSourcing;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Projections;

public sealed record ProjectionRegistration(IProjection Projection, string Category);

/// <summary>Runs every registered projection on its own subscription, and can rebuild one from event zero.</summary>
public sealed class ProjectionHost(
    IEnumerable<ProjectionRegistration> registrations,
    IEventSubscriptionSource source,
    ILogger<ProjectionHost> logger) : BackgroundService, IProjectionRebuilder
{
    private readonly Dictionary<string, Running> _running = [];
    private readonly Dictionary<string, ProjectionRegistration> _byName = registrations.ToDictionary(r => r.Projection.Name);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationToken _stopping;

    private sealed record Running(CancellationTokenSource Cts, Task Task);

    public IReadOnlyCollection<string> Names => _byName.Keys;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        await _gate.WaitAsync(stoppingToken);
        try
        {
            foreach (var registration in _byName.Values)
            {
                Start(registration);
            }
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }

        Task[] tasks;
        lock (_running)
        {
            tasks = [.. _running.Values.Select(r => r.Task)];
        }

        await Task.WhenAll(tasks);
    }

    public async Task RebuildAsync(string name, CancellationToken ct)
    {
        if (!_byName.TryGetValue(name, out var registration))
        {
            throw new KeyNotFoundException($"Unknown projection '{name}'.");
        }

        await _gate.WaitAsync(ct);
        try
        {
            Running? current;
            lock (_running)
            {
                _running.Remove(name, out current);
            }

            if (current is not null)
            {
                await current.Cts.CancelAsync();
                await current.Task;
            }

            await registration.Projection.ResetAsync(ct);
            logger.LogInformation("Projection {Projection} reset, replaying from event zero.", name);
            Start(registration);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Start(ProjectionRegistration registration)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
        var task = Task.Run(() => RunAsync(registration, cts.Token), CancellationToken.None);
        lock (_running)
        {
            _running[registration.Projection.Name] = new Running(cts, task);
        }
    }

    private async Task RunAsync(ProjectionRegistration registration, CancellationToken ct)
    {
        var projection = registration.Projection;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var checkpoint = await projection.GetCheckpointAsync(ct);
                await source.SubscribeAsync(registration.Category, checkpoint, async (e, token) =>
                {
                    await projection.ApplyAsync(e, token);
                    LabMetrics.EventProjected(projection.Name, e.Data.OccurredAt, TimeProvider.System);
                }, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Projection {Projection} failed; resubscribing from its checkpoint.", projection.Name);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }
}

public static class ProjectionServiceCollectionExtensions
{
    /// <summary>With <paramref name="run"/> false the projections are registered but never started, for a replica that only serves requests while another one projects.</summary>
    public static IServiceCollection AddProjectionHost(this IServiceCollection services, bool run = true)
    {
        services.AddSingleton<ProjectionHost>();
        services.AddSingleton<IProjectionRebuilder>(sp => sp.GetRequiredService<ProjectionHost>());
        if (run)
        {
            services.AddHostedService(sp => sp.GetRequiredService<ProjectionHost>());
        }

        return services;
    }

    public static IServiceCollection AddProjection<TProjection>(this IServiceCollection services, string category)
        where TProjection : class, IProjection =>
        services
            .AddSingleton<TProjection>()
            .AddSingleton(sp => new ProjectionRegistration(sp.GetRequiredService<TProjection>(), category));
}
