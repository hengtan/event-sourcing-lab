namespace Lab.Accounts.Contracts;

public sealed record OpenAccountRequest(Guid HolderId, string Currency);

public sealed record MoneyRequest(decimal Amount);

public sealed record AccountResponse(Guid AccountId, Guid HolderId, string Currency, decimal Balance, long Version);
