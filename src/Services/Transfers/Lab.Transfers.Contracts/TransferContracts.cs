namespace Lab.Transfers.Contracts;

public sealed record StartTransferRequest(Guid FromAccountId, Guid ToAccountId, decimal Amount);

/// <summary>One place shows the whole transfer: status, why it failed and every step it went through. That is what orchestration buys.</summary>
public sealed record TransferResponse(Guid TransferId, string Status, string? FailureReason, IReadOnlyList<string> History);
