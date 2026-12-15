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
                AccountKeys.IdOf(e.Stream), opened.HolderId, opened.Currency, 0m, e.Revision, [StatementLines.Of(e)!], opened.TenantId);
        }

        var model = current ?? throw new InvalidOperationException($"Event {e.Data.GetType().Name} arrived before AccountOpened on {e.Stream}.");
        var next = StatementLines.Of(e) is { } line
            ? model with { Balance = model.Balance + line.Amount, Version = e.Revision, Statement = [.. model.Statement, line] }
            : model with { Version = e.Revision };

        return e.Data switch
        {
            HotAccountEnabled h => next with { Swept = new decimal[h.Shards] },
            ShardSwept s => next with { Swept = [.. (model.Swept ?? []).Select((v, k) => k == s.Shard ? s.Credited.ToMajor() : v)] },
            _ => next,
        };
    }
}

/// <summary>The one place that turns an account event into a statement line, so the statement and its search index never disagree on what a line says.</summary>
public static class StatementLines
{
    public static StatementLine? Of(SubscribedEvent e) => e.Data switch
    {
        AccountOpened o => Line(e, "account-opened", 0m, o.OccurredAt, null),
        MoneyDeposited d => Line(e, "deposit", d.Amount.ToMajor(), d.OccurredAt, d.Reference, null, d.CounterpartyAccountId),
        MoneyWithdrawn w => Line(e, "withdrawal", -w.Amount.ToMajor(), w.OccurredAt, w.Reference),
        MoneyTransferred t => Line(e, "transfer-out", -t.Amount.ToMajor(), t.OccurredAt, t.Reference, null, t.DestinationAccountId),
        CardPurchaseAuthorized c => Line(e, "card-purchase", -c.Amount.ToMajor(), c.OccurredAt, c.Reference, c.Merchant),
        ShardSwept s => Line(e, "sweep", s.Amount.ToMajor(), s.OccurredAt, $"sweep:{s.Shard}:{s.ShardRevision}"),
        _ => null,
    };

    private static StatementLine Line(
        SubscribedEvent e, string kind, decimal signedAmount, DateTimeOffset at, string? reference, string? merchant = null, Guid? counterparty = null) =>
        new(kind, signedAmount, at, reference, merchant, e.Data.GetType().Name, counterparty, e.Metadata.CorrelationId, e.Revision);
}

public static class SpendingProjector
{
    public static bool TryGetDebit(IDomainEvent @event, out decimal amount, out DateTimeOffset at)
    {
        (amount, at) = @event switch
        {
            MoneyWithdrawn w => (w.Amount.ToMajor(), w.OccurredAt),
            MoneyTransferred t => (t.Amount.ToMajor(), t.OccurredAt),
            CardPurchaseAuthorized c => (c.Amount.ToMajor(), c.OccurredAt),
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
