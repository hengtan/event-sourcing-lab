using System.Diagnostics;
using Lab.Tenancy;

namespace Lab.Ledger.Infrastructure;

public sealed record OnlineMigrationOptions
{
    public int BatchSize { get; init; } = 500;

    /// <summary>How many catch-up rounds run while the tenant still writes, at most, before the freeze.</summary>
    public int MaxCatchUpRounds { get; init; } = 20;

    /// <summary>The freeze starts as soon as one catch-up round copies this many journals or fewer.</summary>
    public int FreezeWhenBehindAtMost { get; init; } = 50;

    /// <summary>Called after each named step, so a test can act between steps. Steps: copying, round, frozen, switched.</summary>
    public Func<string, CancellationToken, Task>? AfterStep { get; init; }
}

public sealed record OnlineMigrationReport(
    string Tenant,
    string From,
    string To,
    MigrationOutcome Outcome,
    int CopiedWhileOpen,
    int CopiedWhileFrozen,
    int LateCommitsRecovered,
    int Rounds,
    TimeSpan Frozen,
    CellChecksum? Source,
    CellChecksum? Target,
    ShardEntry? Entry,
    string? Reason,
    IReadOnlyList<string> Log);

/// <summary>
/// Moves one tenant's journals between shards while it keeps writing. The directory entry goes to copying, and the tenant still reads and
/// writes on the source while a snapshot and then rounds of catch-up copy every journal booked after the last sequence read. When a round
/// is small enough, the entry goes to frozen and the source fence is raised, which waits for writes in flight. Under the freeze only the
/// tail is copied, plus any journal that committed late below a sequence already read, found by comparing ids. Both shards must then give
/// the same checksum before the entry flips to the target, and each directory change is accepted only from the version this run read.
/// Any failure before the flip lifts the freeze and leaves the tenant on the source.
/// </summary>
public sealed class OnlineTenantMigration(
    IReadOnlyDictionary<string, PostgresJournalStore> shards, ConsistentHashRing ring, ITenantShardDirectory directory, OnlineMigrationOptions? options = null)
{
    private readonly OnlineMigrationOptions _options = options ?? new OnlineMigrationOptions();

    public async Task<OnlineMigrationReport> RunAsync(string tenant, string to, CancellationToken ct)
    {
        tenant = tenant.ToLowerInvariant();
        var move = new Move(tenant, to);
        if (!shards.ContainsKey(to))
        {
            return move.Done(MigrationOutcome.Refused, $"shard '{to}' has no store");
        }

        var entry = await directory.FindAsync(tenant, ct);
        move.From = entry?.Shard ?? ring.ShardFor(tenant);
        move.Entry = entry;
        if (entry is null or { State: ShardEntryState.Active } && move.From == to)
        {
            move.Log.Add($"{tenant} is already on {to}, nothing to do");
            return move.Done(MigrationOutcome.AlreadyThere, null);
        }

        if (entry is { State: not ShardEntryState.Active } && entry.Target != to)
        {
            return move.Done(MigrationOutcome.Refused, $"{tenant} is already moving from {entry.Shard} to {entry.Target}");
        }

        var source = shards[move.From];
        var target = shards[to];
        if (entry is not { State: ShardEntryState.Frozen })
        {
            move.Entry = await directory.CompareAndSetAsync(tenant, entry?.Version ?? 0, move.From, ShardEntryState.Copying, to, "copying", ct);
            if (move.Entry is null)
            {
                return move.Done(MigrationOutcome.Refused, $"the directory entry of {tenant} changed while the move was starting");
            }

            await target.FreezeAsync(tenant, FenceState.Frozen, null, ct);
            move.Log.Add($"{tenant}: {move.From} -> {to} copying (directory version {move.Entry.Version}); writes stay open on {move.From}");
            await StepAsync("copying", ct);

            var copied = await CopyAfterAsync(source, target, move, ct);
            if (copied.Error is { } snapshotError)
            {
                return await AbortAsync(source, move, snapshotError, ct);
            }

            move.CopiedWhileOpen += copied.Count;
            move.Rounds = 1;
            move.Log.Add($"snapshot: {copied.Count} journals up to sequence {move.Watermark}");
            await StepAsync("round", ct);

            while (copied.Count > _options.FreezeWhenBehindAtMost && move.Rounds < _options.MaxCatchUpRounds)
            {
                copied = await CopyAfterAsync(source, target, move, ct);
                if (copied.Error is { } roundError)
                {
                    return await AbortAsync(source, move, roundError, ct);
                }

                move.CopiedWhileOpen += copied.Count;
                move.Rounds++;
                move.Log.Add($"catch-up round {move.Rounds}: {copied.Count} journals up to sequence {move.Watermark}");
                await StepAsync("round", ct);
            }

            move.Entry = await directory.CompareAndSetAsync(tenant, move.Entry.Version, move.From, ShardEntryState.Frozen, to, "frozen", ct);
            if (move.Entry is null)
            {
                return move.Done(MigrationOutcome.Refused, $"the directory entry of {tenant} changed during the copy; nothing was frozen");
            }
        }
        else
        {
            move.Log.Add($"resuming the frozen move of {tenant} from {move.From} to {to}");
        }

        if (move.Entry is not { State: ShardEntryState.Frozen } frozen)
        {
            return move.Done(MigrationOutcome.Refused, $"the directory entry of {tenant} is not frozen");
        }

        var frozenAt = Stopwatch.GetTimestamp();
        await source.FreezeAsync(tenant, FenceState.Frozen, null, ct);
        await target.FreezeAsync(tenant, FenceState.Frozen, null, ct);
        move.Log.Add($"writes frozen on {move.From} (in-flight writes drained), directory version {frozen.Version}");
        await StepAsync("frozen", ct);

        var tail = await CopyAfterAsync(source, target, move, ct);
        if (tail.Error is { } tailError)
        {
            return await AbortAsync(source, move, tailError, ct, frozenAt);
        }

        move.CopiedWhileFrozen += tail.Count;
        var sourceIds = await source.JournalIdsAsync(tenant, ct);
        var targetIds = await target.JournalIdsAsync(tenant, ct);
        if (targetIds.Except(sourceIds).Any())
        {
            return await AbortAsync(source, move, $"{to} holds journals of {tenant} that {move.From} does not have", ct, frozenAt);
        }

        var late = await source.ExportByIdsAsync(tenant, sourceIds.Except(targetIds).ToList(), ct);
        if (late.Count > 0)
        {
            var imported = await target.ImportAsync(tenant, late, ct);
            if (imported.IsFailure)
            {
                return await AbortAsync(source, move, imported.Error.Message, ct, frozenAt);
            }

            move.LateCommitsRecovered = imported.Value;
            move.CopiedWhileFrozen += imported.Value;
        }

        move.Log.Add($"under the freeze: {tail.Count} tail journals and {late.Count} that committed below a sequence already read");

        move.Source = await source.ChecksumAsync(tenant, ct);
        move.Target = await target.ChecksumAsync(tenant, ct);
        if (move.Target.Digest != move.Source.Digest || move.Target.Journals != move.Source.Journals || move.Target.Lines != move.Source.Lines
            || !move.Target.TrialBalanceIsZero || !move.Target.BalancesMatchLines)
        {
            return await AbortAsync(source, move, "the checksums of the two shards differ", ct, frozenAt);
        }

        move.Log.Add(TenantCellMigration.Describe(to, move.Target));

        await target.UnfreezeAsync(tenant, ct);
        await source.FreezeAsync(tenant, FenceState.Moved, to, ct);
        var switched = await directory.CompareAndSetAsync(tenant, frozen.Version, to, ShardEntryState.Active, null, "switched", ct);
        move.Frozen = Stopwatch.GetElapsedTime(frozenAt);
        if (switched is null)
        {
            await target.FreezeAsync(tenant, FenceState.Frozen, null, ct);
            await source.FreezeAsync(tenant, FenceState.Frozen, null, ct);
            return move.Done(MigrationOutcome.Refused, "the directory entry changed during the freeze; the tenant stays frozen until an operator aborts");
        }

        move.Entry = switched;
        move.Log.Add($"switched: {tenant} lives on {to} (directory version {switched.Version}); {move.From} keeps a fence that refuses it");
        await StepAsync("switched", ct);
        return move.Done(MigrationOutcome.Moved, null);
    }

    private async Task<(int Count, string? Error)> CopyAfterAsync(PostgresJournalStore source, PostgresJournalStore target, Move move, CancellationToken ct)
    {
        var count = 0;
        while (true)
        {
            var batch = await source.ExportAfterAsync(move.Tenant, move.Watermark, _options.BatchSize, ct);
            if (batch.Journals.Count == 0)
            {
                return (count, null);
            }

            var imported = await target.ImportAsync(move.Tenant, batch.Journals, ct);
            if (imported.IsFailure)
            {
                return (count, imported.Error.Message);
            }

            count += imported.Value;
            move.Watermark = batch.LastSeq;
        }
    }

    private async Task<OnlineMigrationReport> AbortAsync(PostgresJournalStore source, Move move, string reason, CancellationToken ct, long? frozenAt = null)
    {
        await source.UnfreezeAsync(move.Tenant, ct);
        if (frozenAt is { } started)
        {
            move.Frozen = Stopwatch.GetElapsedTime(started);
        }

        var current = await directory.FindAsync(move.Tenant, ct);
        if (current is { State: not ShardEntryState.Active } && current.Shard == move.From)
        {
            move.Entry = await directory.CompareAndSetAsync(move.Tenant, current.Version, move.From, ShardEntryState.Active, null, "aborted", ct) ?? current;
        }

        move.Log.Add($"aborted: {reason.TrimEnd('.')}; {move.Tenant} stays on {move.From} with writes open, the copies on {move.To} stay fenced and unused");
        return move.Done(MigrationOutcome.Aborted, reason);
    }

    private Task StepAsync(string step, CancellationToken ct) => _options.AfterStep?.Invoke(step, ct) ?? Task.CompletedTask;

    private sealed class Move(string tenant, string to)
    {
        public string Tenant { get; } = tenant;

        public string To { get; } = to;

        public string From { get; set; } = "?";

        public ShardEntry? Entry { get; set; }

        public long Watermark { get; set; }

        public int CopiedWhileOpen { get; set; }

        public int CopiedWhileFrozen { get; set; }

        public int LateCommitsRecovered { get; set; }

        public int Rounds { get; set; }

        public TimeSpan Frozen { get; set; }

        public CellChecksum? Source { get; set; }

        public CellChecksum? Target { get; set; }

        public List<string> Log { get; } = [];

        public OnlineMigrationReport Done(MigrationOutcome outcome, string? reason) =>
            new(Tenant, From, To, outcome, CopiedWhileOpen, CopiedWhileFrozen, LateCommitsRecovered, Rounds, Frozen, Source, Target, Entry, reason, Log);
    }
}
