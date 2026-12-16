using System.Diagnostics;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// The book the application sees when the Ledger runs in cells. Every call finds the tenant (from the journal, the account name or the
/// argument), resolves its cell and talks only to that cell's store, so the domain and the handlers never know cells exist. A tenant that is
/// migrating is refused for writes before any store is touched, and reads keep going to the cell it is leaving until the move completes.
/// Each cell has its own bulkhead for writes: when a cell is slow or locked, its writes hold at most that many slots and the next ones are
/// refused at once, so they never fill the process-wide write capacity that the other cells share. Each call is timed and its failures
/// counted with the cell as a tag.
/// </summary>
public sealed class CellRoutedJournalStore : IJournalStore, IJournalCatalog, IDisposable
{
    private readonly ITenantCellResolver _placements;
    private readonly IReadOnlyDictionary<string, IJournalStore> _cells;
    private readonly Dictionary<string, SemaphoreSlim> _writeSlots;

    public CellRoutedJournalStore(ITenantCellResolver placements, IReadOnlyDictionary<string, IJournalStore> cells, IReadOnlyDictionary<string, int> maxConcurrentWrites)
    {
        _placements = placements;
        _cells = cells;
        _writeSlots = cells.Keys.ToDictionary(c => c, c => new SemaphoreSlim(maxConcurrentWrites[c], maxConcurrentWrites[c]), StringComparer.Ordinal);
    }

    public async Task<Result<PostOutcome>> PostAsync(Journal journal, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var placement = await _placements.ResolveAsync(journal.TenantId, ct);
            if (placement is null)
            {
                return CellErrors.NoPlacement;
            }

            if (placement.State == PlacementState.Migrating)
            {
                LabMetrics.LedgerJournal(placement.Cell, "post", "frozen", Stopwatch.GetTimestamp());
                return CellErrors.TenantMigrating;
            }

            var slots = _writeSlots[placement.Cell];
            if (!await slots.WaitAsync(TimeSpan.Zero, ct))
            {
                LabMetrics.LedgerJournal(placement.Cell, "post", "saturated", Stopwatch.GetTimestamp());
                LabMetrics.LedgerJournalFailed(placement.Cell, "post", "saturated");
                return CellErrors.CellSaturated;
            }

            Result<PostOutcome> result;
            try
            {
                result = await TimedAsync(placement.Cell, "post", store => store.PostAsync(journal, ct), r => r.IsSuccess
                    ? r.Value == PostOutcome.Posted ? "posted" : "duplicate"
                    : r.Error.Code == CellErrors.MigratingCode || r.Error == CellErrors.TenantMoved ? "frozen" : "refused");
            }
            finally
            {
                slots.Release();
            }

            if (result.IsFailure && (result.Error == CellErrors.TenantMoved || result.Error.Code == CellErrors.MigratingCode))
            {
                _placements.Forget(journal.TenantId);
                if (result.Error == CellErrors.TenantMoved && attempt == 0)
                {
                    continue;
                }

                return CellErrors.TenantMigrating;
            }

            return result;
        }
    }

    public Task<long> BalanceAsync(string account, CancellationToken ct) =>
        ReadAsync(TenantOfAccount(account), store => store.BalanceAsync(account, ct), ct);

    public Task<IReadOnlyList<Journal>> JournalsAsync(string account, CancellationToken ct) =>
        ReadAsync(TenantOfAccount(account), store => store.JournalsAsync(account, ct), ct);

    public Task<IReadOnlyDictionary<string, long>> BalancesAsync(string tenantId, CancellationToken ct) =>
        ReadAsync(tenantId, store => store.BalancesAsync(tenantId, ct), ct);

    public Task<Journal?> ByReferenceAsync(string tenantId, string reference, CancellationToken ct) =>
        ReadAsync(tenantId, store => store.ByReferenceAsync(tenantId, reference, ct), ct);

    public Task<IReadOnlyList<Journal>> ByPrefixAsync(string tenantId, string prefix, CancellationToken ct) =>
        ReadAsync(tenantId, store => store is IJournalCatalog catalog
            ? catalog.ByPrefixAsync(tenantId, prefix, ct)
            : throw new InvalidOperationException("The cell's journal store cannot list journals by reference."), ct);

    private async Task<T> ReadAsync<T>(string tenant, Func<IJournalStore, Task<T>> read, CancellationToken ct)
    {
        var placement = await _placements.ResolveAsync(tenant, ct)
            ?? throw new InvalidOperationException($"Tenant '{tenant}' has no cell placement, so its book cannot be read.");
        return await TimedAsync(placement.Cell, "read", read, _ => "read");
    }

    private async Task<T> TimedAsync<T>(string cell, string operation, Func<IJournalStore, Task<T>> call, Func<T, string> outcome)
    {
        var store = _cells[cell];
        var started = Stopwatch.GetTimestamp();
        try
        {
            var result = await call(store);
            LabMetrics.LedgerJournal(cell, operation, outcome(result), started);
            return result;
        }
        catch (Exception ex)
        {
            LabMetrics.LedgerJournal(cell, operation, "error", started);
            LabMetrics.LedgerJournalFailed(cell, operation, Reason(ex));
            throw;
        }
    }

    private static string Reason(Exception ex) => ex switch
    {
        OperationCanceledException => "canceled",
        PostgresException { SqlState: PostgresErrorCodes.QueryCanceled } => "timeout",
        PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable } => "lock",
        NpgsqlException { InnerException: TimeoutException } => "timeout",
        NpgsqlException => "database",
        _ => "exception",
    };

    public void Dispose()
    {
        foreach (var slots in _writeSlots.Values)
        {
            slots.Dispose();
        }
    }

    private static string TenantOfAccount(string account) => account.Split(':', 2)[0];
}
