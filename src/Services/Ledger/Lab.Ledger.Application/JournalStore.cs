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
        Apply(journal, balanceOf) is { IsFailure: true } refused && refused.Error == LedgerErrors.InsufficientFunds;

    /// <summary>
    /// The balance every touched account has after the journal, computed before anything is written. A balance that would not fit in a
    /// <see cref="long"/> refuses the journal with <see cref="LedgerErrors.AmountOverflow"/>, so an overflow never wraps and nothing is persisted.
    /// An overdraft on an account that must stay non-negative refuses it with <see cref="LedgerErrors.InsufficientFunds"/>.
    /// </summary>
    public static Result<IReadOnlyDictionary<string, long>> Apply(Journal journal, Func<string, long> balanceOf)
    {
        var after = new Dictionary<string, long>(StringComparer.Ordinal);
        var overdrawn = false;
        foreach (var group in journal.Postings.GroupBy(p => p.Account))
        {
            var total = group.Aggregate((Int128)balanceOf(group.Key), (sum, p) => sum + p.Amount);
            if (total > long.MaxValue || total < long.MinValue)
            {
                return LedgerErrors.AmountOverflow;
            }

            after[group.Key] = (long)total;
            overdrawn |= AccountCode.MustStayNonNegative(group.Key) && total < 0;
        }

        return overdrawn ? LedgerErrors.InsufficientFunds : after;
    }
}
