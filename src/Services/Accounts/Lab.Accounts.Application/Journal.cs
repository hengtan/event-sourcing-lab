using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.Projections;

namespace Lab.Accounts.Application;

public static class Chart
{
    public const string Cash = "1010";
    public const string CustomerDeposits = "2010";
    public const string CardNetworkPayable = "2020";
    public const string TransferClearing = "2040";

    public static IReadOnlyDictionary<string, string> Names { get; } = new Dictionary<string, string>
    {
        [Cash] = "Caixa e liquidação",
        [CustomerDeposits] = "Depósitos de clientes",
        [CardNetworkPayable] = "Rede do cartão a pagar",
        [TransferClearing] = "Compensação de transferências",
    };
}

public sealed record Posting(string Ledger, Guid? AccountId, decimal Debit, decimal Credit);

public sealed record JournalEntry(
    string Id, Guid AccountId, long Revision, string Kind, DateTimeOffset At, string? Reference, Posting[] Postings,
    string? EventType = null, Guid? CounterpartyAccountId = null, string? CorrelationId = null);

public static class JournalProjector
{
    public static string IdOf(Guid accountId, long revision) => $"{accountId}:{revision:D10}";

    public static bool IsInternalTransfer(string? reference) =>
        reference is not null && (reference.EndsWith(":credit", StringComparison.Ordinal) || reference.EndsWith(":refund", StringComparison.Ordinal));

    private sealed record Parts(string Kind, DateTimeOffset At, string? Reference, Posting[] Postings, Guid? Counterparty = null);

    public static bool TryEntry(SubscribedEvent e, out JournalEntry entry)
    {
        var account = Guid.Parse(AccountKeys.IdOf(e.Stream));
        var parts = e.Data switch
        {
            MoneyDeposited d => new Parts("deposit", d.OccurredAt, d.Reference, Balanced(
                IsInternalTransfer(d.Reference) ? Chart.TransferClearing : Chart.Cash, null, Chart.CustomerDeposits, account, d.Amount.ToMajor()), d.CounterpartyAccountId),
            MoneyWithdrawn w => new Parts("withdrawal", w.OccurredAt, w.Reference, Balanced(Chart.CustomerDeposits, account, Chart.Cash, null, w.Amount.ToMajor())),
            MoneyTransferred t => new Parts("transfer-out", t.OccurredAt, t.Reference, Balanced(Chart.CustomerDeposits, account, Chart.TransferClearing, null, t.Amount.ToMajor()), t.DestinationAccountId),
            CardPurchaseAuthorized c => new Parts("card-purchase", c.OccurredAt, c.Reference, Balanced(Chart.CustomerDeposits, account, Chart.CardNetworkPayable, null, c.Amount.ToMajor())),
            ShardSwept s => new Parts("sweep", s.OccurredAt, $"sweep:{s.Shard}:{s.ShardRevision}", Balanced(Chart.Cash, null, Chart.CustomerDeposits, account, s.Amount.ToMajor())),
            _ => null,
        };

        if (parts is null)
        {
            entry = null!;
            return false;
        }

        entry = new JournalEntry(
            IdOf(account, e.Revision), account, e.Revision, parts.Kind, parts.At, parts.Reference, parts.Postings,
            e.Data.GetType().Name, parts.Counterparty, e.Metadata.CorrelationId);
        return true;
    }

    private static Posting[] Balanced(string debitLedger, Guid? debitAccount, string creditLedger, Guid? creditAccount, decimal amount) =>
        [new Posting(debitLedger, debitAccount, amount, 0m), new Posting(creditLedger, creditAccount, 0m, amount)];
}

public sealed class JournalProjection(IReadModelStore<JournalEntry> store) : IProjection
{
    public const string ProjectionName = "accounts-journal";

    public string Name => ProjectionName;

    public Task<long?> GetCheckpointAsync(CancellationToken ct) => store.GetCheckpointAsync(Name, ct);

    public Task ApplyAsync(SubscribedEvent e, CancellationToken ct) =>
        JournalProjector.TryEntry(e, out var entry)
            ? store.ApplyAsync(Name, e.Position, entry.Id, _ => entry, ct)
            : store.CheckpointAsync(Name, e.Position, ct);

    public Task ResetAsync(CancellationToken ct) => store.ResetAsync(Name, ct);
}

public sealed record TrialLine(string Ledger, string Name, decimal Debit, decimal Credit);

public sealed record Divergence(Guid AccountId, string Reason, decimal Journal, decimal ReadModel);

public sealed record ReconciliationReport(
    DateTimeOffset At, int Entries, int Accounts, int Lagging, decimal Debits, decimal Credits, decimal InTransit,
    IReadOnlyList<TrialLine> Trial, IReadOnlyList<Divergence> Divergences)
{
    public bool Balanced => Debits == Credits;

    public bool Healthy => Balanced && Divergences.Count == 0;
}

/// <summary>
/// Two independent proofs. The journal must balance on its own, and the money each customer holds in the journal must equal the balance
/// the aggregate reports. An account whose projections have not caught up is reported as lagging, never as a divergence.
/// </summary>
public static class Reconciler
{
    public static ReconciliationReport Run(IReadOnlyList<JournalEntry> journal, IReadOnlyList<AccountReadModel> accounts, DateTimeOffset now)
    {
        var postings = journal.SelectMany(j => j.Postings).ToList();
        var trial = Chart.Names
            .Select(n => new TrialLine(n.Key, n.Value, postings.Where(p => p.Ledger == n.Key).Sum(p => p.Debit), postings.Where(p => p.Ledger == n.Key).Sum(p => p.Credit)))
            .ToList();

        var byAccount = journal.GroupBy(j => j.AccountId).ToDictionary(g => g.Key, g => g.ToList());
        var divergences = new List<Divergence>();
        var lagging = 0;

        foreach (var account in accounts)
        {
            var id = Guid.Parse(account.Id);
            var entries = byAccount.GetValueOrDefault(id) ?? [];
            if (entries.Count != account.Statement.Count(l => l.Amount != 0m))
            {
                lagging++;
                continue;
            }

            var held = entries.SelectMany(e => e.Postings)
                .Where(p => p.Ledger == Chart.CustomerDeposits && p.AccountId == id)
                .Sum(p => p.Credit - p.Debit);
            if (held != account.Balance)
            {
                divergences.Add(new Divergence(id, "journal_vs_balance", held, account.Balance));
            }
        }

        var clearing = trial.Single(t => t.Ledger == Chart.TransferClearing);
        return new ReconciliationReport(
            now, journal.Count, accounts.Count, lagging, trial.Sum(t => t.Debit), trial.Sum(t => t.Credit),
            clearing.Credit - clearing.Debit, trial, divergences);
    }
}

public interface IJournalQueries
{
    Task<IReadOnlyList<JournalEntry>> ForAccountAsync(Guid accountId, CancellationToken ct);

    Task<ReconciliationReport> ReconcileAsync(CancellationToken ct);
}

public sealed class JournalQueries(
    IReadModelStore<JournalEntry> journal, IReadModelStore<AccountReadModel> accounts, TimeProvider time) : IJournalQueries
{
    public async Task<IReadOnlyList<JournalEntry>> ForAccountAsync(Guid accountId, CancellationToken ct) =>
        [.. (await journal.ListAsync($"{accountId}:", ct)).OrderBy(e => e.Revision)];

    public async Task<ReconciliationReport> ReconcileAsync(CancellationToken ct) =>
        Reconciler.Run(await journal.ListAsync(string.Empty, ct), await accounts.ListAsync(string.Empty, ct), time.GetUtcNow());
}
