namespace Lab.Ledger.Contracts;

public sealed record FundWalletRequest(Guid CustomerId, string Currency, long AmountMinor);

public sealed record WalletResponse(Guid CustomerId, string Currency, long BalanceMinor, long HeldMinor, long DepositedMinor, string TenantId);

public sealed record OpenDepositRequest(Guid CustomerId, string Currency, long PrincipalMinor, int TermDays, int RewardBasisPoints, string Merchant);

public sealed record DepositResponse(
    Guid DepositId, Guid CustomerId, string TenantId, string Currency, long PrincipalMinor, long RewardMinor, int TermDays, int RewardBasisPoints,
    string Merchant, string Status, DateTimeOffset? MaturesAt);

public sealed record AuthorizeCardRequest(Guid CustomerId, string Currency, long AmountMinor, string Merchant);

public sealed record CaptureCardRequest(long AmountMinor);

public sealed record CardPaymentResponse(
    Guid PaymentId, Guid CustomerId, string TenantId, string Currency, long AuthorizedMinor, long CapturedMinor, string Merchant, string Status);

public sealed record PlaceFundHoldRequest(Guid CustomerId, string Currency, long AmountMinor, string Merchant, int ExpiresInSeconds);

public sealed record CaptureFundHoldRequest(long AmountMinor);

public sealed record FundHoldResponse(
    Guid HoldId, Guid CustomerId, string TenantId, string Currency, long AmountMinor, long CapturedMinor, long ReleasedMinor, string Merchant, string Status,
    DateTimeOffset PlacedAt, DateTimeOffset ExpiresAt);

public sealed record PostingResponse(string Account, long AmountMinor);

public sealed record JournalResponse(Guid JournalId, string Reference, string Memo, DateTimeOffset At, string Currency, IReadOnlyList<PostingResponse> Postings);

public sealed record JournalsResponse(string Account, long BalanceMinor, IReadOnlyList<JournalResponse> Journals);

public sealed record TrialBalanceResponse(string TenantId, bool Balanced, long SumMinor, IReadOnlyDictionary<string, long> Balances);

public sealed record RequestPayoutRequest(Guid CustomerId, string Currency, long AmountMinor, string Destination);

public sealed record PayoutResponse(
    Guid PayoutId, Guid CustomerId, string TenantId, string Currency, long AmountMinor, string Destination, string Status, string? TransferId, string? FailureReason);

public sealed record RunReconciliationRequest(string Currency);

public sealed record DivergenceResponse(string Kind, string Subject, string Detail, long? BookMinor, long? BankMinor);

public sealed record ReconciliationResponse(
    string TenantId, string Currency, int BankLines, int BookLines, int Opened, int AutoResolved, DateTimeOffset At, IReadOnlyList<DivergenceResponse> Divergences);

public sealed record OpsHistoryResponse(DateTimeOffset At, string Actor, string Action, string? Note);

public sealed record OpsItemResponse(
    Guid Id, string TenantId, string Kind, string Subject, string Detail, DateTimeOffset OpenedAt, DateTimeOffset DueAt, string? Owner, string Status,
    string? Resolution, DateTimeOffset? ResolvedAt, bool Overdue, int Version, IReadOnlyList<OpsHistoryResponse> History);

public sealed record AssignOpsItemRequest(string Owner);

public sealed record ResolveOpsItemRequest(string Resolution);

public sealed record OpsSummaryResponse(int Open, int InProgress, int Overdue, int Resolved, int ResolvedInTime);

public sealed record EvidenceItemResponse(bool Found, Guid? Id, string? Kind, string? Subject, string? Status, string? Detail, DateTimeOffset? OpenedAt);

public sealed record EvidencePayoutEventResponse(long Revision, string Type, DateTimeOffset OccurredAt, bool Applied);

public sealed record EvidencePayoutResponse(
    bool Found, Guid? Id, Guid? CustomerId, string? Currency, long? AmountMinor, string? Destination, string? StatusAsOf, string? TransferId, string? FailureReason,
    int EventsApplied, long? LastRevisionApplied, int EventsTotal, IReadOnlyList<EvidencePayoutEventResponse> Events);

public sealed record EvidenceJournalResponse(string Reference, DateTimeOffset At, long ClearingMinor, bool AfterAsOf);

public sealed record EvidenceClearingJournalResponse(string Reference, DateTimeOffset At, long ClearingMinor, bool AfterAsOf);

public sealed record EvidenceBankLineResponse(bool Found, string? Reference, string? TransferId, long? AmountMinor, string? Currency, DateTimeOffset? BookedAt);

public sealed record DivergenceEvidenceResponse(
    string TenantId, string Kind, string Reference, string? Currency, DateTimeOffset AsOf, long? Revision, DateTimeOffset WindowFrom, DateTimeOffset WindowTo,
    int MaxEvents, EvidenceItemResponse Item, EvidencePayoutResponse Payout, IReadOnlyList<EvidenceJournalResponse> PayoutJournals, long? BookSettledMinor,
    long? ClearingBalanceAsOfMinor, int ClearingJournalsApplied, IReadOnlyList<EvidenceClearingJournalResponse> ClearingJournalsNearby, bool Truncated,
    string BankStatement, EvidenceBankLineResponse BankLine);
