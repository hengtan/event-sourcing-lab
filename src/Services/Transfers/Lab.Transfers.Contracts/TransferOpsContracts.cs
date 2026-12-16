namespace Lab.Transfers.Contracts;

public sealed record TransferAttentionHistoryResponse(DateTimeOffset At, string Actor, string Action, string? Note);

/// <summary>
/// A transfer parked in NeedsAttention, as staff see it: the step it stopped on, whether it stopped while undoing that step, why, and the money
/// that left the source and has neither reached the destination nor come back, in minor units of its currency. AmountAtRiskMinor is null only
/// when the currency of an old transfer was never recorded. The item closes by itself once the transfer finishes.
/// </summary>
public sealed record TransferAttentionResponse(
    Guid TransferId, string TenantId, string Step, bool Compensating, string? Reason, bool MoneyAtRisk, long? AmountAtRiskMinor, string? Currency,
    DateTimeOffset OpenedAt, DateTimeOffset DueAt, string? Owner, string Status, string? Resolution, DateTimeOffset? ResolvedAt, bool Overdue,
    string TransferStatus, int Version, IReadOnlyList<TransferAttentionHistoryResponse> History);

/// <summary>Who takes the item, in up to 200 characters. The same Idempotency-Key replays the first answer, so a late retry never takes the item back.</summary>
public sealed record AssignTransferAttentionRequest(string Owner);

/// <summary>Why a person resumes or compensates a parked transfer. Required, up to 500 characters, and kept in the audit trail.</summary>
public sealed record TransferStaffActionRequest(string Reason);

/// <summary>
/// The answer to resume or compensate: the transfer left NeedsAttention and a runner is driving it again. The same Idempotency-Key always
/// returns this same answer and changes nothing more.
/// </summary>
public sealed record TransferStaffActionResponse(
    Guid TransferId, string Action, string Actor, string Reason, DateTimeOffset At, string TransferStatus, TransferAttentionResponse Item);

/// <summary>One staff request against a transfer, accepted or refused, as the audit trail keeps it. For an assignment, Reason holds the owner it named.</summary>
public sealed record TransferStaffActionRecordResponse(
    string Action, string Actor, string Reason, DateTimeOffset At, int Status, string? ErrorCode, string IdempotencyKey);

public sealed record MoneyInTransitTotalResponse(string? Currency, long? AmountMinor, int Transfers);

public sealed record MoneyInTransitBucketResponse(string Bucket, string? Currency, long? AmountMinor, int Transfers);

public sealed record MoneyInTransitLineResponse(
    Guid TransferId, string Status, bool Parked, string? Currency, long? AmountMinor, DateTimeOffset Since, long AgeSeconds, string Bucket);

/// <summary>
/// Money in transit for the caller's tenant: transfers whose debit has neither reached the destination nor come back, totalled per currency
/// and per age bucket (under_5m, 5m_to_1h, 1h_to_24h, over_24h), oldest first. Truncated means there were more than the report reads, so the
/// totals are a lower bound.
/// </summary>
public sealed record MoneyInTransitResponse(
    string TenantId, DateTimeOffset AsOf, int Transfers, long OldestAgeSeconds, IReadOnlyList<MoneyInTransitTotalResponse> Totals,
    IReadOnlyList<MoneyInTransitBucketResponse> Buckets, IReadOnlyList<MoneyInTransitLineResponse> Lines, bool Truncated);
