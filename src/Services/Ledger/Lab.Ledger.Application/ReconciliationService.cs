using Lab.Banking;
using Lab.EventSourcing;
using Lab.Ledger.Domain;

namespace Lab.Ledger.Application;

public sealed record ReconciliationReport(
    string TenantId, string Currency, int BankLines, int BookLines, IReadOnlyList<Divergence> Divergences, int Opened, int AutoResolved, DateTimeOffset At);

/// <summary>
/// Compares what the bank says it settled with what our book says we settled, and puts every difference in the ops queue with an owner
/// slot and a deadline. Running it again is safe: the same difference never opens twice, and one that has healed closes itself.
/// </summary>
public sealed class ReconciliationService(
    IBankingProviderRegistry banks, IJournalStore journals, IAggregateRepository<Payout, Guid> payouts, OpsService ops, TimeProvider time)
{
    private static readonly IReadOnlySet<string> Kinds =
        new HashSet<string>(Enum.GetNames<DivergenceKind>(), StringComparer.Ordinal);

    public async Task<ReconciliationReport> RunAsync(string tenantId, string currency, CancellationToken ct)
    {
        var statement = (await banks.For(tenantId).Provider.GetStatementAsync(ct)).Where(l => string.Equals(l.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToList();
        var book = await BookAsync(tenantId, currency, ct);

        var knownPayouts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in statement.Where(l => book.All(b => b.Reference != l.Reference)))
        {
            if (Guid.TryParseExact(line.Reference, "N", out var id) && await payouts.LoadAsync(id, ct) is { } payout && payout.TenantId == tenantId)
            {
                knownPayouts.Add(line.Reference);
            }
        }

        var divergences = Reconciler.Compare(statement.Select(l => new BankEntry(l.Reference, l.AmountMinor)), book, knownPayouts.Contains);

        var opened = 0;
        foreach (var d in divergences)
        {
            var (_, isNew) = await ops.DetectAsync(tenantId, d.Kind.ToString(), d.Subject, d.Detail, ct);
            opened += isNew ? 1 : 0;
        }

        var resolved = await ops.ConvergeAsync(tenantId, Kinds, divergences.Select(d => d.Subject).ToHashSet(StringComparer.Ordinal), ct);
        return new ReconciliationReport(tenantId, currency, statement.Count, book.Count, divergences, opened, resolved, time.GetUtcNow());
    }

    /// <summary>The payouts our book shows as settled: the journals on the clearing account whose reference says so. Their amount is what reached clearing.</summary>
    private async Task<List<BookEntry>> BookAsync(string tenantId, string currency, CancellationToken ct)
    {
        var clearing = AccountCode.Clearing(tenantId, currency);
        var entries = new List<BookEntry>();
        foreach (var journal in await journals.JournalsAsync(clearing, ct))
        {
            const string prefix = "payout:";
            const string suffix = ":settle";
            if (!journal.Reference.StartsWith(prefix, StringComparison.Ordinal) || !journal.Reference.EndsWith(suffix, StringComparison.Ordinal))
            {
                continue;
            }

            var reference = journal.Reference[prefix.Length..^suffix.Length];
            entries.Add(new BookEntry(reference.Replace("-", string.Empty, StringComparison.Ordinal), journal.Postings.Where(p => p.Account == clearing).Sum(p => p.Amount)));
        }

        return entries;
    }
}
