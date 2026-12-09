using System.Text.Json;

namespace Lab.Accounts.Contracts;

/// <summary>The public, versioned shape other services consume. It is not the internal event: fields are chosen, never leaked.</summary>
public sealed record AccountIntegrationEvent(
    Guid EventId, string Type, Guid AccountId, long Version, DateTimeOffset OccurredAt, JsonElement Data);

public sealed record AccountOpenedData(Guid HolderId, string Currency);

public sealed record MoneyMovedData(decimal Amount, string? Reference);

public sealed record MoneyTransferredData(decimal Amount, Guid DestinationAccountId, string Reference);

public sealed record CardPurchaseData(decimal Amount, string Merchant, string? Reference);

public static class AccountTopics
{
    public const string Events = "accounts.events";
}

public static class AccountEventTypes
{
    public const string Opened = "account.opened.v1";
    public const string MoneyDeposited = "account.money-deposited.v1";
    public const string MoneyWithdrawn = "account.money-withdrawn.v1";
    public const string MoneyTransferred = "account.money-transferred.v1";
    public const string CardPurchaseAuthorized = "account.card-purchase-authorized.v1";
}
