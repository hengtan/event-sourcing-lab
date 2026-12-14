namespace Lab.Transfers.Contracts;

public sealed record StartTransferRequest(Guid FromAccountId, Guid ToAccountId, decimal Amount);

/// <summary>One place shows the whole transfer: status, why it failed and every step it went through. That is what orchestration buys.</summary>
public sealed record TransferStepResponse(string Entry, DateTimeOffset? At);

public sealed record TransferResponse(
    Guid TransferId, string Status, string? FailureReason, IReadOnlyList<string> History,
    Guid? FromAccountId = null, Guid? ToAccountId = null, decimal? Amount = null, DateTimeOffset? StartedAt = null,
    DateTimeOffset? UpdatedAt = null, IReadOnlyList<TransferStepResponse>? Steps = null, string? CorrelationId = null);

public sealed record TransferStateEvent(string State, string? Step, DateTimeOffset At, long Revision, string? FailureReason);

/// <summary>
/// Where a queued transfer stands in the waiting room. State is waiting, released or admitted. Position counts from 1 and can grow when a tenant
/// with fewer tickets in line arrives, because release is fair across tenants. Once released, submit the same transfer with the same Idempotency-Key
/// and the Queue-Token header before SubmitBefore.
/// </summary>
public sealed record WaitingRoomTicketResponse(
    string State, int Position, int Queued, int EstimatedWaitSeconds, int PollAfterSeconds, DateTimeOffset ExpiresAt, DateTimeOffset? SubmitBefore);
