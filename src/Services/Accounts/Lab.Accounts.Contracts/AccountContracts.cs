namespace Lab.Accounts.Contracts;

public sealed record OpenAccountRequest(Guid HolderId, string Currency);

public sealed record MoneyRequest(decimal Amount, string? Reference = null);

public sealed record CardPurchaseRequest(decimal Amount, string Merchant, string? Reference = null);

public sealed record TransferOutRequest(Guid DestinationAccountId, decimal Amount, string Reference);

public sealed record AccountResponse(Guid AccountId, Guid HolderId, string Currency, decimal Balance, long Version);

public sealed record StatementLineResponse(string Kind, decimal Amount, DateTimeOffset At, string? Reference, string? Merchant = null);

public sealed record StatementResponse(Guid AccountId, decimal Balance, IReadOnlyList<StatementLineResponse> Lines);

public sealed record SpendingResponse(Guid AccountId, string Month, decimal Spent);

public sealed record BalanceAtResponse(Guid AccountId, DateTimeOffset At, decimal Balance, long EventsApplied);
