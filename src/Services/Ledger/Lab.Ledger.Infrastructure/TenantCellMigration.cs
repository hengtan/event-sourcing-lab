using System.Globalization;

namespace Lab.Ledger.Infrastructure;

public enum MigrationOutcome
{
    Moved,
    AlreadyThere,
    Aborted,
    Refused,
}

public sealed record MigrationReport(
    string Tenant, string From, string To, MigrationOutcome Outcome, int Copied, CellChecksum? Source, CellChecksum? Target, string? Reason, IReadOnlyList<string> Log);

/// <summary>
/// Moves one tenant's journals from its cell to another, proven by money. The tenant is marked migrating, its writes are frozen in both
/// cells (waiting for writes already in flight), its journals are copied with their ids, and both sides must give the same checksum and a
/// zero trial balance before the placement flips. Any failure before the flip unfreezes the tenant where it was, so an abort leaves it on the
/// source cell unchanged. Running it again continues an interrupted move, or reports that the tenant is already there.
/// </summary>
public sealed class TenantCellMigration(LedgerCells cells, ITenantPlacementDirectory directory)
{
    private LedgerCellTopology Topology => cells.Topology;

    public async Task<MigrationReport> RunAsync(string tenant, string to, CancellationToken ct)
    {
        tenant = tenant.ToLowerInvariant();
        to = to.ToLowerInvariant();
        var log = new List<string>();
        if (Topology.HomeOf(tenant) is not { } home)
        {
            return new MigrationReport(tenant, "?", to, MigrationOutcome.Refused, 0, null, null, $"tenant '{tenant}' is not in the catalog", log);
        }

        if (!Topology.Defines(to))
        {
            return new MigrationReport(tenant, home, to, MigrationOutcome.Refused, 0, null, null, $"cell '{to}' is not defined in Ledger:Cells", log);
        }

        var current = await directory.FindAsync(tenant, ct) ?? new TenantPlacement(tenant, home, PlacementState.Active, null);
        var from = current.Cell;
        if (current.State == PlacementState.Active && from == to)
        {
            log.Add($"{tenant} is already in {to}, nothing to do");
            return new MigrationReport(tenant, from, to, MigrationOutcome.AlreadyThere, 0, null, null, null, log);
        }

        if (current.State == PlacementState.Migrating && current.Target != to)
        {
            return new MigrationReport(tenant, from, to, MigrationOutcome.Refused, 0, null, null,
                $"{tenant} is already migrating from {from} to {current.Target}; abort that move first", log);
        }

        if (!await directory.BeginMoveAsync(tenant, from, to, ct))
        {
            return new MigrationReport(tenant, from, to, MigrationOutcome.Refused, 0, null, null, $"{tenant} left {from} while the move was starting", log);
        }

        log.Add(current.State == PlacementState.Migrating ? $"resuming the move of {tenant} from {from} to {to}" : $"placement of {tenant}: {from} -> {to}, state migrating");

        await cells[from].FreezeAsync(tenant, FenceState.Frozen, null, ct);
        await cells[to].FreezeAsync(tenant, FenceState.Frozen, null, ct);
        log.Add($"writes frozen in {from} and {to} (in-flight writes drained)");

        var source = await cells[from].ChecksumAsync(tenant, ct);
        log.Add(Describe(from, source));
        if (!source.TrialBalanceIsZero || !source.BalancesMatchLines)
        {
            return await AbortAsync(tenant, from, to, 0, source, null, "the source book is not healthy (trial balance or balances do not match the lines)", log, ct);
        }

        var journals = await cells[from].ExportAsync(tenant, ct);
        var imported = await cells[to].ImportAsync(tenant, journals, ct);
        if (imported.IsFailure)
        {
            return await AbortAsync(tenant, from, to, 0, source, await cells[to].ChecksumAsync(tenant, ct), imported.Error.Message, log, ct);
        }

        log.Add($"copied {imported.Value} of {journals.Count} journals into {to} ({journals.Count - imported.Value} were already there)");

        var target = await cells[to].ChecksumAsync(tenant, ct);
        log.Add(Describe(to, target));
        if (target.Digest != source.Digest || target.Journals != source.Journals || target.Lines != source.Lines || !target.TrialBalanceIsZero || !target.BalancesMatchLines)
        {
            return await AbortAsync(tenant, from, to, imported.Value, source, target, "the checksums of the two cells differ", log, ct);
        }

        log.Add("checksums match: same journals, lines, sums per account and currency, balances and trial balance");

        await cells[to].UnfreezeAsync(tenant, ct);
        await cells[from].FreezeAsync(tenant, FenceState.Moved, to, ct);
        if (!await directory.CompleteMoveAsync(tenant, from, to, ct))
        {
            await cells[to].FreezeAsync(tenant, FenceState.Frozen, null, ct);
            await cells[from].FreezeAsync(tenant, FenceState.Frozen, null, ct);
            return new MigrationReport(tenant, from, to, MigrationOutcome.Refused, imported.Value, source, target,
                "the placement changed during the move; the tenant stays frozen until an operator runs abort", log);
        }

        log.Add($"placement flipped: {tenant} lives in {to}, writes open there; {from} keeps a fence that refuses the tenant");
        return new MigrationReport(tenant, from, to, MigrationOutcome.Moved, imported.Value, source, target, null, log);
    }

    /// <summary>Ends an interrupted move: the tenant is unfrozen in the cell it was leaving and stays there. A tenant not migrating is left alone.</summary>
    public async Task<MigrationReport> AbortAsync(string tenant, CancellationToken ct)
    {
        tenant = tenant.ToLowerInvariant();
        var current = await directory.FindAsync(tenant, ct);
        if (current is not { State: PlacementState.Migrating, Target: { } target })
        {
            return new MigrationReport(tenant, current?.Cell ?? Topology.HomeOf(tenant) ?? "?", "-", MigrationOutcome.Refused, 0, null, null, $"{tenant} is not migrating", []);
        }

        return await AbortAsync(tenant, current.Cell, target, 0, null, null, "aborted by an operator", [], ct);
    }

    private async Task<MigrationReport> AbortAsync(
        string tenant, string from, string to, int copied, CellChecksum? source, CellChecksum? target, string reason, List<string> log, CancellationToken ct)
    {
        await cells[from].UnfreezeAsync(tenant, ct);
        await directory.AbortMoveAsync(tenant, from, ct);
        reason = reason.TrimEnd('.');
        log.Add($"aborted: {reason}; {tenant} stays in {from}, writes open there again; copies left in {to} stay fenced and unused");
        return new MigrationReport(tenant, from, to, MigrationOutcome.Aborted, copied, source, target, reason, log);
    }

    public static string Describe(string cell, CellChecksum sum) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{cell}: journals={sum.Journals} lines={sum.Lines} accounts={sum.Accounts.Count} trial balance {string.Join(", ", sum.TrialBalance.Select(t => $"{t.Key}={t.Value}"))} digest={sum.Digest[..16]}");
}
