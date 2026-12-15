using System.Diagnostics.Metrics;
using Lab.Ledger.Application;
using Lab.SharedKernel;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

/// <summary>The streaming replica of the ledger database, kept apart from the primary <see cref="NpgsqlDataSource"/> so nothing writes through it by accident.</summary>
public sealed class ReplicaDataSource(NpgsqlDataSource dataSource) : IAsyncDisposable
{
    public NpgsqlDataSource Value => dataSource;

    public ValueTask DisposeAsync() => dataSource.DisposeAsync();
}

/// <summary>
/// The primary's current WAL position (<c>pg_current_wal_lsn</c>) and the replica's replay position (<c>pg_last_wal_replay_lsn</c>).
/// Asked after a commit, the primary's position is at or past the commit record, so a replica that replayed up to it shows that write.
/// </summary>
public sealed class PostgresWalPositions(NpgsqlDataSource primary, ReplicaDataSource replica, TimeProvider time) : IWalPositions
{
    public async Task<WalPosition> PrimaryAsync(CancellationToken ct)
    {
        await using var command = primary.CreateCommand("SELECT pg_current_wal_lsn()::text");
        return Parse(await command.ExecuteScalarAsync(ct)) ?? throw new InvalidOperationException("The primary did not report a WAL position.");
    }

    public async Task<WalPosition?> ReplayedAsync(CancellationToken ct)
    {
        await using var command = replica.Value.CreateCommand("SELECT CASE WHEN pg_is_in_recovery() THEN pg_last_wal_replay_lsn()::text END");
        return Parse(await command.ExecuteScalarAsync(ct));
    }

    public async Task<ReplicaLag> LagAsync(CancellationToken ct)
    {
        var head = await PrimaryAsync(ct);
        await using var command = replica.Value.CreateCommand(
            "SELECT CASE WHEN pg_is_in_recovery() THEN pg_last_wal_replay_lsn()::text END, pg_last_xact_replay_timestamp()");
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var replayed = reader.IsDBNull(0) ? (WalPosition?)null : Parse(reader.GetString(0));
        TimeSpan? since = reader.IsDBNull(1) ? null : time.GetUtcNow() - reader.GetFieldValue<DateTimeOffset>(1);
        long? bytes = replayed is { } r ? (long)(head.Value > r.Value ? head.Value - r.Value : 0) : null;
        return new ReplicaLag(head, replayed, bytes, since);
    }

    private static WalPosition? Parse(object? value) =>
        value is string text && WalPosition.TryParse(text, out var position) ? position : null;
}

/// <summary>Replica reads and lag, published on the shared Lab meter as lab.ledger.replica.reads and lab.ledger.replica.lag_bytes.</summary>
public static class ReplicaMetrics
{
    private static readonly Counter<long> Reads = LabMetrics.Meter.CreateCounter<long>(
        "lab.ledger.replica.reads", description: "Ledger reads routed between primary and replica, by source (primary, replica) and reason (unpinned, caught_up, replica_behind, replica_unavailable, replica_not_replaying).");

    private static readonly Histogram<double> Wait = LabMetrics.Meter.CreateHistogram<double>(
        "lab.ledger.replica.wait", unit: "s", description: "Time a read carrying X-Min-Position waited for the replica before it was routed.");

    private static long _lagBytes = -1;

    static ReplicaMetrics() =>
        LabMetrics.Meter.CreateObservableGauge(
            "lab.ledger.replica.lag_bytes", () => Interlocked.Read(ref _lagBytes), unit: "By",
            description: "WAL bytes the primary has written that the replica has not replayed yet, sampled in the background. -1 means the replica could not be read.");

    public static long LastLagBytes => Interlocked.Read(ref _lagBytes);

    public static void Routed(ReadRoute route)
    {
        Reads.Add(1, new KeyValuePair<string, object?>("source", route.Source == ReadSource.Replica ? "replica" : "primary"), new KeyValuePair<string, object?>("reason", route.Reason));
        if (route.Reason != ReadReasons.Unpinned)
        {
            Wait.Record(route.Waited.TotalSeconds);
        }
    }

    public static void Lag(long? bytes) => Interlocked.Exchange(ref _lagBytes, bytes ?? -1);
}

/// <summary>Samples the replica lag every Postgres:ReplicaLagSampleSeconds (5 by default) so the gauge has something to report.</summary>
internal sealed class ReplicaLagSampler(IWalPositions positions, TimeSpan every, TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(every, time);
        do
        {
            try
            {
                ReplicaMetrics.Lag((await positions.LagAsync(stoppingToken)).Bytes);
            }
            catch (Exception e) when ((e is NpgsqlException or TimeoutException or InvalidOperationException) && !stoppingToken.IsCancellationRequested)
            {
                ReplicaMetrics.Lag(null);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
