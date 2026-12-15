using Lab.EventSourcing;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Projections;

public sealed record ProjectionRegistration(IProjection Projection, string Category);

/// <summary>
/// Runs every registered projection on its own subscription, and can rebuild one from event zero. With leader election on, the projections
/// run only while this replica holds the projections lease, and every checkpoint write carries the fencing token of that term.
/// </summary>
public sealed class ProjectionHost(
    IEnumerable<ProjectionRegistration> registrations,
    IEventSubscriptionSource source,
    ILogger<ProjectionHost> logger,
    LeaderElection? election = null) : BackgroundService, IProjectionRebuilder
{
    public const string Role = "projections";

    private readonly Dictionary<string, Running> _running = [];
    private readonly Dictionary<string, ProjectionRegistration> _byName = registrations.ToDictionary(r => r.Projection.Name);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationToken _stopping;
    private long? _fence;
    private bool _active;

    private sealed record Running(CancellationTokenSource Cts, Task Task);

    public IReadOnlyCollection<string> Names => _byName.Keys;

    /// <summary>True while this replica runs the projections: always when election is off, only during a held lease when it is on.</summary>
    public bool IsActive => Volatile.Read(ref _active);

    /// <summary>The fencing token of the current term, or null when election is off or this replica is not leading.</summary>
    public long? FencingToken => _fence;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        (election ?? LeaderElection.Off).RunAsLeaderAsync(Role, RunTermAsync, stoppingToken);

    private async Task RunTermAsync(long? fence, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _stopping = ct;
            _fence = fence;
            Volatile.Write(ref _active, true);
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
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException)
        {
        }

        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            Volatile.Write(ref _active, false);
            Task[] tasks;
            lock (_running)
            {
                tasks = [.. _running.Values.Select(r => r.Task)];
                _running.Clear();
            }

            await Task.WhenAll(tasks);
            _fence = null;
        }
        finally
        {
            _gate.Release();
        }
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
            if (!IsActive)
            {
                throw new NotLeaderException($"This replica does not run the projections, so it cannot rebuild '{name}'.");
            }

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

            try
            {
                using (ProjectionFence.Enter(_fence))
                {
                    await registration.Projection.ResetAsync(ct);
                }
            }
            catch (FencedWriteRejectedException e)
            {
                throw new NotLeaderException($"A newer leader owns '{name}', so this replica cannot rebuild it.", e);
            }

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
        var fence = _fence;
        var task = Task.Run(() => RunAsync(registration, fence, cts.Token), CancellationToken.None);
        lock (_running)
        {
            _running[registration.Projection.Name] = new Running(cts, task);
        }
    }

    private async Task RunAsync(ProjectionRegistration registration, long? fence, CancellationToken ct)
    {
        using var term = ProjectionFence.Enter(fence);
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
            catch (FencedWriteRejectedException ex)
            {
                logger.LogWarning(ex, "Projection {Projection} was fenced off by a newer leader; this replica stops projecting it.", projection.Name);
                return;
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
        services.TryAddSingleton(LeadershipOptions.Default);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp => new LeaderElection(
            sp.GetService<ILeaseStore>(), sp.GetRequiredService<LeadershipOptions>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<ILoggerFactory>()));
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
