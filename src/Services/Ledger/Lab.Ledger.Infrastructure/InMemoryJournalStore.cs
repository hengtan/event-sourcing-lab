using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;

namespace Lab.Ledger.Infrastructure;

public sealed class InMemoryJournalStore : IJournalStore, IJournalCatalog
{
    private readonly object _gate = new();
    private readonly List<Journal> _journals = [];
    private readonly Dictionary<(string Tenant, string Reference), Journal> _byReference = [];
    private readonly Dictionary<string, long> _balances = [];

    public Task<Result<PostOutcome>> PostAsync(Journal journal, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_byReference.TryGetValue((journal.TenantId, journal.Reference), out var existing))
            {
                return Task.FromResult<Result<PostOutcome>>(JournalRules.SameLines(existing, journal) ? PostOutcome.Duplicate : LedgerErrors.ReferenceReused);
            }

            var after = JournalRules.Apply(journal, a => _balances.GetValueOrDefault(a));
            if (after.IsFailure)
            {
                return Task.FromResult<Result<PostOutcome>>(after.Error);
            }

            _journals.Add(journal);
            _byReference[(journal.TenantId, journal.Reference)] = journal;
            foreach (var (account, balance) in after.Value)
            {
                _balances[account] = balance;
            }

            return Task.FromResult<Result<PostOutcome>>(PostOutcome.Posted);
        }
    }

    public Task<long> BalanceAsync(string account, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_balances.GetValueOrDefault(account));
        }
    }

    public Task<IReadOnlyList<Journal>> JournalsAsync(string account, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<Journal>>(_journals.Where(j => j.Postings.Any(p => p.Account == account)).ToList());
        }
    }

    public Task<IReadOnlyDictionary<string, long>> BalancesAsync(string tenantId, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyDictionary<string, long>>(
                _balances.Where(b => b.Key.StartsWith(tenantId + ":", StringComparison.Ordinal)).ToDictionary(b => b.Key, b => b.Value));
        }
    }

    public Task<IReadOnlyList<Journal>> ByPrefixAsync(string tenantId, string prefix, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<Journal>>(
                _journals.Where(j => j.TenantId == tenantId && j.Reference.StartsWith(prefix, StringComparison.Ordinal)).ToList());
        }
    }

    public Task<Journal?> ByReferenceAsync(string tenantId, string reference, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_byReference.GetValueOrDefault((tenantId, reference)));
        }
    }
}
