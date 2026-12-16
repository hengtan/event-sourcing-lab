using System.Globalization;
using Lab.Ledger.Domain;

namespace Lab.Ledger.Application;

/// <summary>
/// An account whose stored balance is not what its postings add up to. <paramref name="Stored"/> is null when the account has postings but
/// no balance row. A sum beyond 64 bits is reported at the nearest 64-bit limit, so a tampered amount can never hide the drift behind an overflow.
/// </summary>
public sealed record BalanceDrift(string Account, long? Stored, long FromPostings)
{
    /// <summary>How far the stored balance is from the postings, never wrapped.</summary>
    public Int128 Difference => (Int128)(Stored ?? 0) - FromPostings;
}

/// <summary>A journal whose lines do not add up to zero, or that has no lines left.</summary>
public sealed record UnbalancedJournal(Guid JournalId, string Reference, long Sum, int Lines);

/// <summary>What one tenant's book looked like in one consistent snapshot. <paramref name="Cell"/> is null for the single journal store.</summary>
public sealed record TenantBookCheck(
    string? Cell, string TenantId, long Accounts, long Journals, IReadOnlyList<BalanceDrift> Drifts, IReadOnlyList<UnbalancedJournal> Unbalanced)
{
    public bool Clean => Drifts.Count == 0 && Unbalanced.Count == 0;
}

public sealed record BookIntegrityReport(IReadOnlyList<TenantBookCheck> Tenants, int Opened, DateTimeOffset At)
{
    public bool Clean => Tenants.All(t => t.Clean);

    public int Drifts => Tenants.Sum(t => t.Drifts.Count);

    public int Unbalanced => Tenants.Sum(t => t.Unbalanced.Count);
}

/// <summary>
/// Recomputes every balance from the postings and every journal's sum, for every tenant, inside one read-only snapshot, so a write that
/// commits while the check runs is seen whole or not at all and never shows up as drift.
/// </summary>
public interface IBookIntegrity
{
    Task<IReadOnlyList<TenantBookCheck>> VerifyAsync(CancellationToken ct);
}

/// <summary>
/// The nightly answer to "would we notice someone editing the book?". The service can only append to the book, so a balance that no longer
/// matches its postings, or a journal that no longer adds up to zero, means the database was changed around the service. Each finding opens
/// an ops item with a four hour deadline. Running it again opens nothing new while the item is open, and an item never closes by itself.
/// A resolved item reopens while its finding is still there, and nothing booked through the service clears one: the owner corrects an
/// unbalanced journal and rebuilds a drifted balance from its postings (see the correct-journal and repair-balances commands of the Ledger binary).
/// </summary>
public sealed class BookIntegrityCheck(IBookIntegrity book, OpsService ops, TimeProvider time)
{
    public async Task<BookIntegrityReport> RunAsync(CancellationToken ct)
    {
        var tenants = await book.VerifyAsync(ct);
        var opened = 0;
        foreach (var tenant in tenants)
        {
            foreach (var drift in tenant.Drifts)
            {
                var (_, isNew) = await ops.DetectAsync(tenant.TenantId, BookIntegrityKinds.BalanceDrift, Subject(tenant.Cell, drift.Account), Describe(drift), ct);
                opened += isNew ? 1 : 0;
            }

            foreach (var journal in tenant.Unbalanced)
            {
                var (_, isNew) = await ops.DetectAsync(
                    tenant.TenantId, BookIntegrityKinds.UnbalancedJournal, Subject(tenant.Cell, $"journal:{journal.Reference}"), Describe(journal), ct);
                opened += isNew ? 1 : 0;
            }
        }

        return new BookIntegrityReport(tenants, opened, time.GetUtcNow());
    }

    /// <summary>The same finding in another cell is another item, since each cell keeps its own copy of the tenant's lines.</summary>
    public static string Subject(string? cell, string subject) => cell is null ? subject : $"{subject}@{cell}";

    public static string Describe(BalanceDrift drift) =>
        drift.Stored is { } stored
            ? string.Create(CultureInfo.InvariantCulture,
                $"The stored balance of {drift.Account} is {stored}, but its postings add up to {drift.FromPostings}. {DriftRepair}")
            : string.Create(CultureInfo.InvariantCulture,
                $"{drift.Account} has postings that add up to {drift.FromPostings}, but no stored balance. {DriftRepair}");

    public static string Describe(UnbalancedJournal journal) =>
        journal.Lines == 0
            ? string.Create(CultureInfo.InvariantCulture,
                $"Journal {journal.Reference} ({journal.JournalId:N}) has no lines left. Its lines were deleted outside the service. Insert them back from a backup as the owner, since the book refuses changes but not additions.")
            : string.Create(CultureInfo.InvariantCulture,
                $"Journal {journal.Reference} ({journal.JournalId:N}) has {Counted(journal.Lines, "line that adds", "lines that add")} up to {journal.Sum} instead of zero. Its lines were changed outside the service. Find the account whose line was changed, then run correct-journal as the owner: in one transaction it takes the difference back off that account into the tenant's suspense account, sets both balances to their postings and accepts this journal.");

    private const string DriftRepair =
        "The book was changed outside the service. A journal booked through the service moves the balance and the postings together, so it cannot clear this. If a journal of the same tenant is reported as not adding up to zero, close that one first with correct-journal, since repair-balances refuses to sum an edited line into money. Once you know the postings are right, run repair-balances as the owner: it rebuilds every drifted balance in the database from its postings, with the book locked while it runs.";

    /// <summary>The count followed by the singular or the plural phrase, so a report about one account does not read "1 accounts".</summary>
    public static string Counted(long count, string one, string many) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? one : many)}");
}
