using Lab.Accounts.Domain;
using Lab.EventSourcing;

namespace Lab.Accounts.Application;

public sealed record AccountView(Guid AccountId, Guid HolderId, string Currency, decimal Balance, long Version, string TenantId = "default");

public sealed record StatementLine(
    string Kind, decimal Amount, DateTimeOffset At, string? Reference, string? Merchant = null,
    string? EventType = null, Guid? CounterpartyAccountId = null, string? CorrelationId = null, long? Revision = null);

/// <summary><see cref="Swept"/> is null for an ordinary account; for a hot one it holds, per shard, the running total already swept into <see cref="Balance"/>.</summary>
public sealed record AccountReadModel(
    string Id, Guid HolderId, string Currency, decimal Balance, long Version, StatementLine[] Statement, string TenantId = "default",
    decimal[]? Swept = null);

public static class AccountReadModelViews
{
    public static AccountView Of(AccountReadModel m) => new(Guid.Parse(m.Id), m.HolderId, m.Currency, m.Balance, m.Version, m.TenantId);
}

public sealed record HolderAccount(string Id, Guid HolderId, Guid AccountId, string Currency, string TenantId);

public sealed record MonthlySpending(string Id, Guid AccountId, string Month, decimal Spent);

public static class AccountKeys
{
    public static string IdOf(StreamId stream) => stream.Value[(ServiceCollectionExtensions.StreamCategory.Length + 1)..];
}

/// <summary>Pure folds: the same code feeds the Mongo store, the in-memory store and the replay tests.</summary>
public static class AccountProjector
{
    public static AccountReadModel Apply(AccountReadModel? current, SubscribedEvent e)
    {
        if (e.Data is AccountOpened opened)
        {
            return new AccountReadModel(
                AccountKeys.IdOf(e.Stream), opened.HolderId, opened.Currency, 0m, e.Revision,
                [new StatementLine("account-opened", 0m, opened.OccurredAt, null, null, nameof(AccountOpened), null, e.Metadata.CorrelationId, e.Revision)], opened.TenantId);
        }

        var model = current ?? throw new InvalidOperationException($"Event {e.Data.GetType().Name} arrived before AccountOpened on {e.Stream}.");

        return e.Data switch
        {
            MoneyDeposited d => Move(model, e, "deposit", d.Amount, d.OccurredAt, d.Reference, null, d.CounterpartyAccountId),
            MoneyWithdrawn w => Move(model, e, "withdrawal", -w.Amount, w.OccurredAt, w.Reference),
            MoneyTransferred t => Move(model, e, "transfer-out", -t.Amount, t.OccurredAt, t.Reference, null, t.DestinationAccountId),
            CardPurchaseAuthorized c => Move(model, e, "card-purchase", -c.Amount, c.OccurredAt, c.Reference, c.Merchant),
            HotAccountEnabled h => model with { Version = e.Revision, Swept = new decimal[h.Shards] },
            ShardSwept s => Move(model, e, "sweep", s.Amount, s.OccurredAt, $"sweep:{s.Shard}:{s.ShardRevision}") with
            {
                Swept = [.. (model.Swept ?? []).Select((v, k) => k == s.Shard ? s.Credited : v)],
            },
            _ => model with { Version = e.Revision },
        };
    }

    private static AccountReadModel Move(
        AccountReadModel model, SubscribedEvent e, string kind, decimal signedAmount, DateTimeOffset at, string? reference,
        string? merchant = null, Guid? counterparty = null) =>
        model with
        {
            Balance = model.Balance + signedAmount,
            Version = e.Revision,
            Statement = [.. model.Statement, new StatementLine(
                kind, signedAmount, at, reference, merchant, e.Data.GetType().Name, counterparty, e.Metadata.CorrelationId, e.Revision)],
        };
}

public static class SpendingProjector
{
    public static bool TryGetDebit(IDomainEvent @event, out decimal amount, out DateTimeOffset at)
    {
        (amount, at) = @event switch
        {
            MoneyWithdrawn w => (w.Amount, w.OccurredAt),
            MoneyTransferred t => (t.Amount, t.OccurredAt),
            CardPurchaseAuthorized c => (c.Amount, c.OccurredAt),
            _ => (0m, default),
        };
        return amount > 0;
    }

    public static string KeyFor(string accountId, DateTimeOffset at) => $"{accountId}:{at.UtcDateTime:yyyy-MM}";

    public static MonthlySpending Apply(MonthlySpending? current, string accountId, DateTimeOffset at, decimal amount) =>
        current is null
            ? new MonthlySpending(KeyFor(accountId, at), Guid.Parse(accountId), at.UtcDateTime.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture), amount)
            : current with { Spent = current.Spent + amount };
}
