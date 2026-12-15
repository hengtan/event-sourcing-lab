using System.Text.Json.Serialization;
using Lab.EventSourcing;
using Lab.SharedKernel;

namespace Lab.Accounts.Domain;

[EventType("account.opened.v1")]
public sealed record AccountOpened(
    Guid EventId, DateTimeOffset OccurredAt, Guid AccountId, Guid HolderId, string Currency, string TenantId = "default")
    : DomainEvent(EventId, OccurredAt);

/// <summary>Amounts travel as <see cref="AmountMinor"/> in the minor unit of <see cref="Currency"/>; <see cref="Amount"/> is the same value as a <see cref="Money"/>.</summary>
[EventType("account.money-deposited.v3")]
public sealed record MoneyDeposited(
    Guid EventId, DateTimeOffset OccurredAt, long AmountMinor, string Currency, string? Reference, string Channel = DepositChannels.Api,
    Guid? CounterpartyAccountId = null)
    : DomainEvent(EventId, OccurredAt)
{
    [JsonIgnore]
    public Money Amount => AccountMoney.Of(AmountMinor, Currency);
}

public static class DepositChannels
{
    public const string Api = "api";
    public const string Legacy = "legacy";
}

[EventType("account.money-withdrawn.v2")]
public sealed record MoneyWithdrawn(Guid EventId, DateTimeOffset OccurredAt, long AmountMinor, string Currency, string? Reference)
    : DomainEvent(EventId, OccurredAt)
{
    [JsonIgnore]
    public Money Amount => AccountMoney.Of(AmountMinor, Currency);
}

[EventType("account.money-transferred.v2")]
public sealed record MoneyTransferred(
    Guid EventId, DateTimeOffset OccurredAt, long AmountMinor, string Currency, Guid DestinationAccountId, string Reference)
    : DomainEvent(EventId, OccurredAt)
{
    [JsonIgnore]
    public Money Amount => AccountMoney.Of(AmountMinor, Currency);
}

[EventType("account.card-purchase-authorized.v2")]
public sealed record CardPurchaseAuthorized(
    Guid EventId, DateTimeOffset OccurredAt, long AmountMinor, string Currency, string Merchant, string? Reference)
    : DomainEvent(EventId, OccurredAt)
{
    [JsonIgnore]
    public Money Amount => AccountMoney.Of(AmountMinor, Currency);
}

[EventType("account.hot-enabled.v1")]
public sealed record HotAccountEnabled(Guid EventId, DateTimeOffset OccurredAt, int Shards)
    : DomainEvent(EventId, OccurredAt);

/// <summary><see cref="CreditedMinor"/> is the shard's running total at <see cref="ShardRevision"/>; <see cref="AmountMinor"/> is what this sweep moved into the primary balance.</summary>
[EventType("account.shard-swept.v2")]
public sealed record ShardSwept(
    Guid EventId, DateTimeOffset OccurredAt, int Shard, long ShardRevision, long CreditedMinor, long AmountMinor, string Currency)
    : DomainEvent(EventId, OccurredAt)
{
    [JsonIgnore]
    public Money Amount => AccountMoney.Of(AmountMinor, Currency);

    [JsonIgnore]
    public Money Credited => AccountMoney.Of(CreditedMinor, Currency);
}

[EventType("account-shard.opened.v1")]
public sealed record AccountShardOpened(Guid EventId, DateTimeOffset OccurredAt, Guid AccountId, int Shard, string Currency, string TenantId)
    : DomainEvent(EventId, OccurredAt);

/// <summary><see cref="TotalMinor"/> is the shard's running total including this credit, so the newest event alone tells what the shard holds.</summary>
[EventType("account-shard.credited.v2")]
public sealed record AccountShardCredited(
    Guid EventId, DateTimeOffset OccurredAt, long AmountMinor, long TotalMinor, string Currency, string Token, string? Reference,
    Guid? CounterpartyAccountId = null)
    : DomainEvent(EventId, OccurredAt)
{
    [JsonIgnore]
    public Money Amount => AccountMoney.Of(AmountMinor, Currency);

    [JsonIgnore]
    public Money Total => AccountMoney.Of(TotalMinor, Currency);
}

internal static class AccountMoney
{
    public static Money Of(long minor, string currency) => Money.Of(minor, Lab.SharedKernel.Currency.From(currency));
}
