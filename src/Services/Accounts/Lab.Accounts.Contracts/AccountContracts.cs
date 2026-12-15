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

/// <summary>
/// One merchant the account has paid. Match is prefix when the name or one of its words starts with what was typed, fuzzy when only
/// trigram similarity found it. Uses counts the statement lines with this merchant.
/// </summary>
public sealed record MerchantSuggestionResponse(string Merchant, string Match, double Score, long Uses, DateTimeOffset LastSeenAt);

/// <summary>Merchant suggestions for a prefix, prefix matches first. An empty list means no merchant of this account is close.</summary>
public sealed record MerchantSuggestionsResponse(Guid AccountId, string Prefix, IReadOnlyList<MerchantSuggestionResponse> Items);

/// <summary>
/// One movement type in one week, in minor units of the series currency. The prior fields are the same ISO week a year earlier: null
/// when that week does not exist, zero when it had no movement. TotalChangeBasisPoints is null when the prior total is null or zero.
/// </summary>
/// <summary>
/// Minor unit amounts (TotalMinor, PriorTotalMinor, TotalDeltaMinor) are base 10 integer strings, because a sum of movements has no bound
/// below 2^53 and a JavaScript number would round it. Counts and basis points stay numbers: a count would need billions of movements a
/// second for a whole week to pass 2^53, and basis points outside that range come back null.
/// </summary>
public sealed record AnalyticsMovementResponse(
    string Type, long Count, string TotalMinor, long? PriorCount, string? PriorTotalMinor, long? CountDelta, string? TotalDeltaMinor, long? TotalChangeBasisPoints);

public sealed record AnalyticsWeekResponse(string Week, DateOnly Start, string? PriorWeek, IReadOnlyList<AnalyticsMovementResponse> Movements);

/// <summary>
/// A tenant's weekly series in one currency, read from a projection. Weeks run from From to To with every movement type in every week,
/// zero included. Exponent is the number of decimals of a minor unit. TimeZone is the IANA zone the weeks are cut in, the tenant's own,
/// so a week runs from Monday 00:00 to Sunday 24:00 on the bank's wall clock. LastMovementAt is the newest movement the projection has counted.
/// </summary>
public sealed record TenantAnalyticsResponse(
    string TenantId, string Currency, string TimeZone, int Exponent, string From, string To, DateTimeOffset? LastMovementAt, IReadOnlyList<string> Types,
    IReadOnlyList<AnalyticsWeekResponse> Weeks, IReadOnlyList<AnalyticsMovementResponse> Totals);

/// <summary>
/// Opens a resumable KYC upload for the customer HolderId. Kind is identity-front, identity-back, proof-of-address or selfie; ContentType
/// is application/pdf, image/jpeg or image/png; SizeBytes is the exact size of the file, which fixes how it is cut into parts.
/// </summary>
public sealed record StartKycUploadRequest(Guid HolderId, string Kind, string FileName, string ContentType, long SizeBytes);

public sealed record KycUploadedPartResponse(int PartNumber, long Size, string ETag);

/// <summary>Send exactly Size bytes of the file, starting at (PartNumber - 1) * PartSize, as the body of a PUT to Url before UrlExpiresAt.</summary>
public sealed record KycPendingPartResponse(int PartNumber, long Size, string Url, DateTimeOffset UrlExpiresAt);

/// <summary>
/// Where an upload stands. UploadedParts are already in the bucket; every part in PendingParts still has to be sent, each with a fresh
/// pre-signed URL. Ask again after a failure to resume, and complete the upload once PendingParts is empty.
/// </summary>
public sealed record KycUploadResponse(
    Guid DocumentId, string Status, long SizeBytes, long PartSize, int PartCount, DateTimeOffset UploadExpiresAt,
    IReadOnlyList<KycUploadedPartResponse> UploadedParts, IReadOnlyList<KycPendingPartResponse> PendingParts);

public sealed record KycRejectionResponse(string Code, string Message);

/// <summary>
/// A KYC document. Status is uploading, pending, scanning, verified, rejected or expired. Only a verified document has a DownloadUrl, a
/// pre-signed URL that works until DownloadExpiresAt; ask again for a fresh one.
/// </summary>
public sealed record KycDocumentResponse(
    Guid DocumentId, Guid HolderId, string Kind, string FileName, string ContentType, long SizeBytes, string Status, DateTimeOffset CreatedAt,
    DateTimeOffset UploadExpiresAt, DateTimeOffset? UploadedAt = null, DateTimeOffset? DecidedAt = null, KycRejectionResponse? Rejection = null,
    string? DownloadUrl = null, DateTimeOffset? DownloadExpiresAt = null);
