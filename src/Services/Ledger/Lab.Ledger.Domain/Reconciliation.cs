namespace Lab.Ledger.Domain;

public enum DivergenceKind
{
    /// <summary>The bank settled a transfer we have no payout for.</summary>
    UnknownAtLedger,

    /// <summary>The bank settled a payout that our book does not show as settled.</summary>
    StatusMismatch,

    /// <summary>Our book says settled, and the bank has no such transfer.</summary>
    MissingAtBank,

    /// <summary>Both sides agree it settled, and not for the same amount.</summary>
    AmountMismatch,

}

public sealed record Divergence(DivergenceKind Kind, string Subject, string Detail, long? BookMinor, long? BankMinor);

public sealed record BookEntry(string Reference, long AmountMinor);

public sealed record BankEntry(string Reference, long AmountMinor);

/// <summary>
/// Compares our book with the bank's statement and says where they disagree. Pure: it only looks at what it is given,
/// so every kind of divergence can be tested without a bank, a database or a clock.
/// </summary>
public static class Reconciler
{
    /// <param name="bank">What the bank says it settled.</param>
    /// <param name="book">What our journals say we settled.</param>
    /// <param name="payoutExists">Whether a payout with that reference exists at all.</param>
    public static IReadOnlyList<Divergence> Compare(
        IEnumerable<BankEntry> bank, IEnumerable<BookEntry> book, Func<string, bool> payoutExists)
    {
        var bankByReference = bank.GroupBy(b => b.Reference).ToDictionary(g => g.Key, g => g.Sum(x => x.AmountMinor));
        var bookByReference = book.GroupBy(b => b.Reference).ToDictionary(g => g.Key, g => g.Sum(x => x.AmountMinor));
        var found = new List<Divergence>();

        foreach (var (reference, bankAmount) in bankByReference.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (bookByReference.TryGetValue(reference, out var bookAmount))
            {
                if (bookAmount != bankAmount)
                {
                    found.Add(new Divergence(DivergenceKind.AmountMismatch, reference, $"The book settled {bookAmount} and the bank settled {bankAmount}.", bookAmount, bankAmount));
                }
            }
            else if (payoutExists(reference))
            {
                found.Add(new Divergence(DivergenceKind.StatusMismatch, reference, "The bank settled this payout, but the book does not show it as settled.", null, bankAmount));
            }
            else
            {
                found.Add(new Divergence(DivergenceKind.UnknownAtLedger, reference, "The bank settled a transfer that no payout of ours refers to.", null, bankAmount));
            }
        }

        foreach (var (reference, bookAmount) in bookByReference.Where(b => !bankByReference.ContainsKey(b.Key)).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            found.Add(new Divergence(DivergenceKind.MissingAtBank, reference, "The book shows this payout as settled and the bank has no such transfer.", bookAmount, null));
        }

        return found;
    }
}
