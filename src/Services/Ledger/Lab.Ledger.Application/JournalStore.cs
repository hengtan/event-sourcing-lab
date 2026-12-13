using Lab.Ledger.Domain;
using Lab.SharedKernel;

namespace Lab.Ledger.Application;

public enum PostOutcome
{
    Posted,
    Duplicate,
}

/// <summary>
/// The append-only book. Posting is atomic: either every line lands, or none does. Posting the same reference with the same lines
/// again changes nothing and says so, which is what makes every retry in the service safe.
/// </summary>
public interface IJournalStore
{
    Task<Result<PostOutcome>> PostAsync(Journal journal, CancellationToken ct);

    Task<long> BalanceAsync(string account, CancellationToken ct);

    Task<IReadOnlyList<Journal>> JournalsAsync(string account, CancellationToken ct);

    Task<IReadOnlyDictionary<string, long>> BalancesAsync(string tenantId, CancellationToken ct);

    Task<Journal?> ByReferenceAsync(string tenantId, string reference, CancellationToken ct);
}

public static class JournalRules
{
    public static bool SameLines(Journal a, Journal b) =>
        a.TenantId == b.TenantId && a.Currency == b.Currency
        && a.Postings.OrderBy(p => p.Account, StringComparer.Ordinal).SequenceEqual(b.Postings.OrderBy(p => p.Account, StringComparer.Ordinal));

    /// <summary>The balance each account would have after the journal, for the accounts that must never go below zero.</summary>
    public static bool WouldOverdraw(Journal journal, Func<string, long> balanceOf) =>
        journal.Postings
            .GroupBy(p => p.Account)
            .Any(g => AccountCode.MustStayNonNegative(g.Key) && balanceOf(g.Key) + g.Sum(p => p.Amount) < 0);
}
