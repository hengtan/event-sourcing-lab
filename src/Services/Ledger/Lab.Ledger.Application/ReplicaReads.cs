using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Lab.Ledger.Application;

/// <summary>
/// A point in the primary's write-ahead log, written the way Postgres prints a pg_lsn ("16/B374D848"). A write hands it to the client
/// as a token, and a read that carries it is served only by a copy that has replayed at least that far.
/// </summary>
public readonly record struct WalPosition(ulong Value) : IComparable<WalPosition>
{
    public static bool TryParse([NotNullWhen(true)] string? text, out WalPosition position)
    {
        position = default;
        if (string.IsNullOrEmpty(text) || text.Length > 17)
        {
            return false;
        }

        var slash = text.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == text.Length - 1 || slash > 8 || text.Length - slash - 1 > 8)
        {
            return false;
        }

        if (!uint.TryParse(text.AsSpan(0, slash), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var high)
            || !uint.TryParse(text.AsSpan(slash + 1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var low))
        {
            return false;
        }

        position = new WalPosition(((ulong)high << 32) | low);
        return true;
    }

    public int CompareTo(WalPosition other) => Value.CompareTo(other.Value);

    public static bool operator <(WalPosition left, WalPosition right) => left.Value < right.Value;

    public static bool operator >(WalPosition left, WalPosition right) => left.Value > right.Value;

    public static bool operator <=(WalPosition left, WalPosition right) => left.Value <= right.Value;

    public static bool operator >=(WalPosition left, WalPosition right) => left.Value >= right.Value;

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Value >> 32:X}/{Value & 0xFFFFFFFFUL:X}");
}

/// <summary>How far the replica is behind the primary: bytes of WAL it has received or not yet replayed, and the age of the last transaction it replayed.</summary>
public sealed record ReplicaLag(WalPosition Primary, WalPosition? Replayed, long? Bytes, TimeSpan? SinceLastReplay);

/// <summary>Reads the WAL positions that decide where a read may go. The replica answers null when it is not replaying (it was promoted or is not a standby).</summary>
public interface IWalPositions
{
    Task<WalPosition> PrimaryAsync(CancellationToken ct);

    Task<WalPosition?> ReplayedAsync(CancellationToken ct);

    Task<ReplicaLag> LagAsync(CancellationToken ct);
}

public sealed record ReplicaReadOptions(TimeSpan MaxWait, TimeSpan PollInterval)
{
    public static ReplicaReadOptions Default { get; } = new(TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(10));
}

public enum ReadSource
{
    Primary,
    Replica,
}

public static class ReadReasons
{
    public const string Unpinned = "unpinned";
    public const string CaughtUp = "caught_up";
    public const string ReplicaBehind = "replica_behind";
    public const string ReplicaUnavailable = "replica_unavailable";
    public const string NotReplaying = "replica_not_replaying";
}

public sealed record ReadRoute(ReadSource Source, string Reason, TimeSpan Waited);

/// <summary>
/// Decides, for one read, whether the replica may serve it. A read with no token goes to the replica and accepts its lag. A read that
/// carries the position its own write committed at waits, polling the replica's replay position, until the replica reaches it, and goes
/// to the primary instead when the replica does not get there within <see cref="ReplicaReadOptions.MaxWait"/>, does not answer, or is not replaying.
/// A replica that already answered behind and then runs out the wait on a later check is still behind, not unavailable: the last check only got
/// what was left of the wait, so a slow answer there says the bound was reached, not that the replica went away.
/// </summary>
public sealed class ReadYourWritesRouter(IWalPositions positions, ReplicaReadOptions options, TimeProvider time)
{
    public ReplicaReadOptions Options => options;

    public async Task<ReadRoute> RouteAsync(WalPosition? atLeast, CancellationToken ct)
    {
        if (atLeast is not { } target)
        {
            return new ReadRoute(ReadSource.Replica, ReadReasons.Unpinned, TimeSpan.Zero);
        }

        var started = time.GetTimestamp();
        var answered = false;
        while (true)
        {
            WalPosition? replayed;
            try
            {
                replayed = await ReplayedWithinAsync(started, ct);
            }
            catch (TimeoutException) when (answered && !ct.IsCancellationRequested)
            {
                return new ReadRoute(ReadSource.Primary, ReadReasons.ReplicaBehind, time.GetElapsedTime(started));
            }
            catch (Exception e) when (ReplicaFailures.IsUnavailable(e) && !ct.IsCancellationRequested)
            {
                return new ReadRoute(ReadSource.Primary, ReadReasons.ReplicaUnavailable, time.GetElapsedTime(started));
            }

            if (replayed is null)
            {
                return new ReadRoute(ReadSource.Primary, ReadReasons.NotReplaying, time.GetElapsedTime(started));
            }

            answered = true;

            if (replayed.Value >= target)
            {
                return new ReadRoute(ReadSource.Replica, ReadReasons.CaughtUp, time.GetElapsedTime(started));
            }

            if (time.GetElapsedTime(started) >= options.MaxWait)
            {
                return new ReadRoute(ReadSource.Primary, ReadReasons.ReplicaBehind, time.GetElapsedTime(started));
            }

            await Task.Delay(options.PollInterval, time, ct);
        }
    }

    /// <summary>
    /// A replica that hangs instead of refusing (a frozen host, a dropped network) would otherwise hold the read for the driver's own
    /// timeouts, which are seconds long. The question gets only what is left of the wait, and a replica that does not answer in that
    /// time counts as unavailable. The abandoned query keeps its own timeout, and its failure is observed so it never surfaces later.
    /// A timer may fire a fraction of a millisecond before the clock says the time is up, so a timeout waits out what the clock still
    /// owes before it is reported: a read that falls back to the primary on a timeout has always waited the whole wait.
    /// </summary>
    private async Task<WalPosition?> ReplayedWithinAsync(long started, CancellationToken ct)
    {
        var remaining = options.MaxWait - time.GetElapsedTime(started);
        var question = positions.ReplayedAsync(ct);
        try
        {
            return await question.WaitAsync(remaining > options.PollInterval ? remaining : options.PollInterval, time, ct);
        }
        catch (TimeoutException)
        {
            _ = question.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            for (var owed = options.MaxWait - time.GetElapsedTime(started); owed > TimeSpan.Zero; owed = options.MaxWait - time.GetElapsedTime(started))
            {
                await Task.Delay(owed, time, ct);
            }

            throw;
        }
    }
}

public sealed record RoutedRead<T>(T Value, ReadRoute Route);

/// <summary>
/// Runs one read against the store the router picked. Writes never come here: they always use the primary book. A replica that fails
/// during the read itself sends the same read to the primary, so a replica outage costs latency and never an error.
/// </summary>
public sealed class ReplicaRoutedReads(IJournalStore primary, IJournalStore replica, ReadYourWritesRouter router)
{
    public async Task<RoutedRead<T>> ReadAsync<T>(WalPosition? atLeast, Func<IJournalStore, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        var route = await router.RouteAsync(atLeast, ct);
        if (route.Source == ReadSource.Replica)
        {
            try
            {
                return new RoutedRead<T>(await read(replica, ct), route);
            }
            catch (Exception e) when (ReplicaFailures.IsUnavailable(e) && !ct.IsCancellationRequested)
            {
                route = route with { Source = ReadSource.Primary, Reason = ReadReasons.ReplicaUnavailable };
            }
        }

        return new RoutedRead<T>(await read(primary, ct), route);
    }
}

internal static class ReplicaFailures
{
    public static bool IsUnavailable(Exception e) => e is DbException or TimeoutException or IOException;
}
