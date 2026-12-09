using Lab.EventSourcing;

namespace Lab.Accounts.Domain;

[EventType("account.opened.v1")]
public sealed record AccountOpened(
    Guid EventId, DateTimeOffset OccurredAt, Guid AccountId, Guid HolderId, string Currency)
    : DomainEvent(EventId, OccurredAt);

[EventType("account.money-deposited.v1")]
public sealed record MoneyDeposited(Guid EventId, DateTimeOffset OccurredAt, decimal Amount, string? Reference)
    : DomainEvent(EventId, OccurredAt);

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
