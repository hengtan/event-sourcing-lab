using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Projections;

/// <summary>A held lease: who holds it and the fencing token of this term, which only grows across terms of the same resource.</summary>
public sealed record LeaseGrant(string Resource, string Holder, long Token);

/// <summary>
/// Where leases live. Acquire succeeds only when nobody holds an unexpired lease, and every successful acquire returns a token greater
/// than every token handed out before for that resource. Expiry is judged by the store's own clock, never by the caller's.
/// </summary>
public interface ILeaseStore
{
    Task<LeaseGrant?> TryAcquireAsync(string resource, string holder, TimeSpan ttl, CancellationToken ct);

    /// <summary>Extends the lease only while the same holder still holds the same term and it has not expired yet.</summary>
    Task<bool> RenewAsync(LeaseGrant grant, TimeSpan ttl, CancellationToken ct);

    /// <summary>Expires the lease now if it is still this term, keeping the token so the next term still counts up.</summary>
    Task ReleaseAsync(LeaseGrant grant, CancellationToken ct);
}

public sealed record LeadershipOptions(string Scope, string Holder, TimeSpan Ttl, TimeSpan RenewEvery, TimeSpan RetryEvery)
{
    public static LeadershipOptions Default { get; } = new(
        "lab", $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2));

    /// <summary>The leader stops acting this long before the lease would expire by its own clock, so a slow renewal steps it down first.</summary>
    public TimeSpan SafetyMargin => Ttl / 5;
}

/// <summary>
/// Campaigns for one resource and runs the given work only while it holds the lease. The work receives the grant, whose token it must
/// carry on every write, and a token that is cancelled the moment leadership is lost, released or the host stops.
/// </summary>
public sealed class LeaderElector(string resource, ILeaseStore leases, LeadershipOptions options, TimeProvider time, ILogger logger)
{
    private LeaseGrant? _grant;

    public string Resource => resource;

    public LeaseGrant? Current => Volatile.Read(ref _grant);

    public bool IsLeader => Current is not null;

    public async Task RunAsync(Func<LeaseGrant, CancellationToken, Task> lead, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var sentAt = time.GetTimestamp();
            LeaseGrant? grant = null;
            try
            {
                grant = await leases.TryAcquireAsync(resource, options.Holder, options.Ttl, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Campaign for {Resource} could not reach the lease store.", resource);
            }

            if (grant is not null)
            {
                logger.LogInformation("{Holder} leads {Resource} with fencing token {Token}.", options.Holder, resource, grant.Token);
                await LeadAsync(grant, sentAt, lead, ct);
            }

            if (!await DelayAsync(options.RetryEvery, ct))
            {
                return;
            }
        }
    }

    private async Task LeadAsync(LeaseGrant grant, long sentAt, Func<LeaseGrant, CancellationToken, Task> lead, CancellationToken ct)
    {
        using var leading = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Volatile.Write(ref _grant, grant);
        var work = Task.Run(() => lead(grant, leading.Token), CancellationToken.None);
        var validUntil = sentAt + Ticks(options.Ttl - options.SafetyMargin);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var left = time.GetElapsedTime(time.GetTimestamp(), validUntil);
                if (left <= TimeSpan.Zero)
                {
                    logger.LogWarning("{Resource}: the lease ran out before it was renewed; stepping down.", resource);
                    return;
                }

                var tick = Task.Delay(left < options.RenewEvery ? left : options.RenewEvery, time, ct);
                await Task.WhenAny(work, tick);
                if (work.IsCompleted || ct.IsCancellationRequested)
                {
                    return;
                }

                if (!tick.IsCompletedSuccessfully)
                {
                    continue;
                }

                var renewSentAt = time.GetTimestamp();
                try
                {
                    if (!await leases.RenewAsync(grant, options.Ttl, ct))
                    {
                        logger.LogWarning("{Resource}: token {Token} lost its lease; stepping down.", resource, grant.Token);
                        return;
                    }

                    validUntil = renewSentAt + Ticks(options.Ttl - options.SafetyMargin);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "{Resource}: renewing token {Token} failed; still leading until the lease runs out.", resource, grant.Token);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _grant, null);
            await leading.CancelAsync();
            try
            {
                await work;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "{Resource}: the leader's work failed.", resource);
            }

            try
            {
                await leases.ReleaseAsync(grant, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "{Resource}: releasing token {Token} failed; it expires on its own.", resource, grant.Token);
            }
        }
    }

    private long Ticks(TimeSpan span) => (long)(span.TotalSeconds * time.TimestampFrequency);

    private async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, time, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>
/// One elector per role (projections, sweeper, exports), so each role can lead from a different replica. Without a lease store election is
/// off and <see cref="For"/> returns null: the caller runs as it always did, on every replica that starts it.
/// </summary>
public sealed class LeaderElection
{
    private readonly ILeaseStore? _leases;
    private readonly LeadershipOptions _options;
    private readonly TimeProvider _time;
    private readonly ILoggerFactory _loggers;
    private readonly ConcurrentDictionary<string, LeaderElector> _electors = new();

    public LeaderElection(ILeaseStore? leases, LeadershipOptions options, TimeProvider time, ILoggerFactory? loggers = null)
    {
        _leases = leases;
        _options = options;
        _time = time;
        _loggers = loggers ?? NullLoggerFactory.Instance;
    }

    public static LeaderElection Off { get; } = new(null, LeadershipOptions.Default, TimeProvider.System);

    public bool Enabled => _leases is not null;

    public LeadershipOptions Options => _options;

    public LeaderElector? For(string role) =>
        _leases is null
            ? null
            : _electors.GetOrAdd(role, r => new LeaderElector($"{_options.Scope}/{r}", _leases, _options, _time, _loggers.CreateLogger<LeaderElector>()));

    /// <summary>Runs <paramref name="work"/> only while this replica leads <paramref name="role"/>, or always when election is off.</summary>
    public Task RunAsLeaderAsync(string role, Func<long?, CancellationToken, Task> work, CancellationToken ct) =>
        For(role) is { } elector
            ? elector.RunAsync((grant, leading) => work(grant.Token, leading), ct)
            : work(null, ct);
}
