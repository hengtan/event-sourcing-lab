using Lab.SharedKernel;

namespace Lab.Ledger.Domain;

/// <summary>
/// One line of a journal. Amounts are minor units (pence, cents, centavos).
/// A positive amount raises the account's balance, a negative one lowers it, so the lines of a journal always add up to zero.
/// </summary>
public sealed record Posting(string Account, long Amount);

public sealed record Journal(
    Guid Id, string Reference, string TenantId, string Currency, string Memo, DateTimeOffset At, IReadOnlyList<Posting> Postings)
{
    public static Result<Journal> Create(string reference, string tenantId, string currency, string memo, DateTimeOffset at, IEnumerable<Posting> postings)
    {
        var lines = postings.ToList();
        if (string.IsNullOrWhiteSpace(reference))
        {
            return LedgerErrors.ReferenceRequired;
        }

        if (!Lab.SharedKernel.Currency.TryFrom(currency, out _))
        {
            return LedgerErrors.InvalidCurrency;
        }

        if (lines.Count < 2)
        {
            return LedgerErrors.TooFewPostings;
        }

        if (lines.Any(l => l.Amount == 0))
        {
            return LedgerErrors.ZeroAmount;
        }

        if (lines.Any(l => !AccountCode.IsValid(l.Account, tenantId, currency)))
        {
            return LedgerErrors.InvalidAccount;
        }

        if (lines.Aggregate(Int128.Zero, (sum, l) => sum + l.Amount) != 0)
        {
            return LedgerErrors.Unbalanced;
        }

        return new Journal(Guid.CreateVersion7(), reference, tenantId, currency, memo, at, lines);
    }
}

public static class LedgerErrors
{
    public static readonly Error ReferenceRequired = Error.Validation("ledger.reference_required", "A journal needs a unique reference.");
    public static readonly Error InvalidCurrency = Error.Validation("ledger.invalid_currency", "Currency must be a supported upper case ISO 4217 code.");
    public static readonly Error TooFewPostings = Error.Validation("ledger.too_few_postings", "A journal needs at least two postings.");
    public static readonly Error ZeroAmount = Error.Validation("ledger.zero_amount", "A posting cannot be zero.");
    public static readonly Error InvalidAccount = Error.Validation("ledger.invalid_account", "Every account must belong to the journal's tenant and currency.");
    public static readonly Error Unbalanced = Error.Validation("ledger.unbalanced", "The postings of a journal must add up to zero.");
    public static readonly Error InsufficientFunds = Error.BusinessRule("ledger.insufficient_funds", "Insufficient funds.");
    public static readonly Error AmountOverflow = Error.Validation("ledger.amount_overflow", "The journal would take a balance beyond what a 64-bit amount can hold. Nothing was posted.");
    public static readonly Error ReferenceReused = Error.Conflict("ledger.reference_reused", "This reference was already used for a different journal.");

    public static readonly Error KeyReused = Error.BusinessRule("idempotency.key_reuse", "This Idempotency-Key was already used with a different request.");
}
