using Lab.EventSourcing;

namespace Lab.Accounts.Domain;

[EventType("account.opened.v1")]
public sealed record AccountOpened(
    Guid EventId, DateTimeOffset OccurredAt, Guid AccountId, Guid HolderId, string Currency, string TenantId = "default")
    : DomainEvent(EventId, OccurredAt);

[EventType("account.money-deposited.v2")]
public sealed record MoneyDeposited(
    Guid EventId, DateTimeOffset OccurredAt, decimal Amount, string? Reference, string Channel = DepositChannels.Api, Guid? CounterpartyAccountId = null)
    : DomainEvent(EventId, OccurredAt);

public static class DepositChannels
{
    public const string Api = "api";
    public const string Legacy = "legacy";
}

public static class AccountUpcasters
{
    public static IEnumerable<IEventUpcaster> All { get; } =
    [
        new DelegateEventUpcaster("account.money-deposited.v1", "account.money-deposited.v2",
            payload => payload["channel"] ??= DepositChannels.Legacy),
    ];
}

[EventType("account.money-withdrawn.v1")]
public sealed record MoneyWithdrawn(Guid EventId, DateTimeOffset OccurredAt, decimal Amount, string? Reference)
    : DomainEvent(EventId, OccurredAt);

[EventType("account.money-transferred.v1")]
public sealed record MoneyTransferred(
    Guid EventId, DateTimeOffset OccurredAt, decimal Amount, Guid DestinationAccountId, string Reference)
    : DomainEvent(EventId, OccurredAt);

[EventType("account.card-purchase-authorized.v1")]
public sealed record CardPurchaseAuthorized(
    Guid EventId, DateTimeOffset OccurredAt, decimal Amount, string Merchant, string? Reference)
    : DomainEvent(EventId, OccurredAt);

[EventType("account.hot-enabled.v1")]
public sealed record HotAccountEnabled(Guid EventId, DateTimeOffset OccurredAt, int Shards)
    : DomainEvent(EventId, OccurredAt);

/// <summary><see cref="Credited"/> is the shard's running total at <see cref="ShardRevision"/>; <see cref="Amount"/> is what this sweep moved into the primary balance.</summary>
[EventType("account.shard-swept.v1")]
public sealed record ShardSwept(Guid EventId, DateTimeOffset OccurredAt, int Shard, long ShardRevision, decimal Credited, decimal Amount)
    : DomainEvent(EventId, OccurredAt);

[EventType("account-shard.opened.v1")]
public sealed record AccountShardOpened(Guid EventId, DateTimeOffset OccurredAt, Guid AccountId, int Shard, string Currency, string TenantId)
    : DomainEvent(EventId, OccurredAt);

/// <summary><see cref="Total"/> is the shard's running total including this credit, so the newest event alone tells what the shard holds.</summary>
[EventType("account-shard.credited.v1")]
public sealed record AccountShardCredited(
    Guid EventId, DateTimeOffset OccurredAt, decimal Amount, decimal Total, string Token, string? Reference, Guid? CounterpartyAccountId = null)
    : DomainEvent(EventId, OccurredAt);
