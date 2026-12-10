namespace Lab.Transfers.Contracts;

public sealed record StartTransferRequest(Guid FromAccountId, Guid ToAccountId, decimal Amount);

/// <summary>One place shows the whole transfer: status, why it failed and every step it went through. That is what orchestration buys.</summary>
public sealed record TransferStepResponse(string Entry, DateTimeOffset? At);

public sealed record TransferResponse(
    Guid TransferId, string Status, string? FailureReason, IReadOnlyList<string> History,
    Guid? FromAccountId = null, Guid? ToAccountId = null, decimal? Amount = null, DateTimeOffset? StartedAt = null,
    DateTimeOffset? UpdatedAt = null, IReadOnlyList<TransferStepResponse>? Steps = null, string? CorrelationId = null);

public sealed record TransferStateEvent(string State, string? Step, DateTimeOffset At, long Revision, string? FailureReason);
