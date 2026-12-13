namespace Lab.Accounts.Contracts;

public sealed record OpenAccountRequest(Guid HolderId, string Currency);

public sealed record MoneyRequest(decimal Amount, string? Reference = null, Guid? CounterpartyAccountId = null);

public sealed record CardPurchaseRequest(decimal Amount, string Merchant, string? Reference = null);

public sealed record TransferOutRequest(Guid DestinationAccountId, decimal Amount, string Reference);

public sealed record AccountSummary(Guid AccountId, string Currency, string TenantId);

public sealed record AccountListResponse(IReadOnlyList<AccountSummary> Accounts);

public sealed record AccountResponse(Guid AccountId, Guid HolderId, string Currency, decimal Balance, long Version, string TenantId);

public sealed record StatementLineResponse(
    string Id, string Kind, string EventType, decimal Amount, DateTimeOffset At, string? Reference, string? Merchant = null,
    Guid? CounterpartyAccountId = null, string? CorrelationId = null, long? Revision = null);

public sealed record StatementResponse(Guid AccountId, decimal Balance, IReadOnlyList<StatementLineResponse> Lines);

public sealed record SpendingResponse(Guid AccountId, string Month, decimal Spent);

public sealed record BalanceAtResponse(Guid AccountId, DateTimeOffset At, decimal Balance, long EventsApplied);

public sealed record PostingResponse(string Ledger, string LedgerName, Guid? AccountId, decimal Debit, decimal Credit);

public sealed record JournalEntryResponse(
    string Id, long Revision, string Kind, string EventType, DateTimeOffset At, string? Reference, IReadOnlyList<PostingResponse> Postings,
    Guid? CounterpartyAccountId = null, string? CorrelationId = null);

public sealed record JournalResponse(Guid AccountId, IReadOnlyList<JournalEntryResponse> Entries);

public sealed record TrialLineResponse(string Ledger, string Name, decimal Debit, decimal Credit);

public sealed record DivergenceResponse(Guid AccountId, string Reason, decimal Journal, decimal ReadModel);

public sealed record ReconciliationResponse(
    DateTimeOffset At, bool Healthy, bool Balanced, int Entries, int Accounts, int Lagging, decimal Debits, decimal Credits, decimal InTransit,
    IReadOnlyList<TrialLineResponse> Trial, IReadOnlyList<DivergenceResponse> Divergences);

public sealed record AccountChangedEvent(decimal Balance, string Currency, long Revision, DateTimeOffset OccurredAt);

/// <summary>One event of the tenant feed: the integration envelope the broker carries, plus the cursor that resumes right after it.</summary>
public sealed record TenantEventResponse(
    string Cursor, Guid EventId, string Type, Guid AccountId, long Version, DateTimeOffset OccurredAt, System.Text.Json.JsonElement Data);

public sealed record TenantEventPageResponse(IReadOnlyList<TenantEventResponse> Events, string? Next, bool HasMore);
