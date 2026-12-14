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

/// <summary>Asks for the statement lines whose instant falls in [from, to). The only format is csv.</summary>
public sealed record CreateStatementExportRequest(DateTimeOffset From, DateTimeOffset To, string? Format = "csv");

public sealed record StatementExportErrorResponse(string Code, string Message);

/// <summary>
/// An export job. Status is pending, running, ready, failed or expired. When ready, DownloadUrl is a pre-signed URL that works until
/// DownloadExpiresAt; ask again for a fresh one. ExpiresAt is when the bucket deletes the file.
/// </summary>
public sealed record StatementExportResponse(
    Guid ExportId, Guid AccountId, string Status, string Format, DateTimeOffset From, DateTimeOffset To, DateTimeOffset CreatedAt, int Attempts,
    int? Rows = null, long? Bytes = null, DateTimeOffset? ReadyAt = null, string? DownloadUrl = null, DateTimeOffset? DownloadExpiresAt = null,
    DateTimeOffset? ExpiresAt = null, StatementExportErrorResponse? Error = null);

/// <summary>One statement line that matched, with its rank: higher is better, and the scale depends on the match kind.</summary>
public sealed record StatementSearchHitResponse(
    string Id, string Kind, string EventType, decimal Amount, DateTimeOffset At, string? Reference, string? Merchant,
    Guid? CounterpartyAccountId, string? CorrelationId, long Revision, double Rank);

/// <summary>
/// A page of search results. Match is fulltext when the words matched, fuzzy when only the trigram fallback found something, and none
/// when nothing did. NextOffset is null on the last page.
/// </summary>
public sealed record StatementSearchResponse(
    Guid AccountId, string Query, string Match, int Offset, int Limit, int? NextOffset, IReadOnlyList<StatementSearchHitResponse> Items);
