namespace Lab.Banking;

public enum BankTransferStatus
{
    Pending,
    Settled,
    Failed,
}

/// <summary>What we ask a bank or a banking-as-a-service provider to do. The reference is ours and doubles as the provider's idempotency key.</summary>
public sealed record BankTransferRequest(string Reference, string TenantId, string Currency, long AmountMinor, string Destination);

public sealed record BankTransfer(string TransferId, string Reference, BankTransferStatus Status, long AmountMinor, string Currency);

/// <summary>One settled outbound transfer as the bank's own statement lists it. Reconciliation compares these with our book.</summary>
public sealed record BankStatementLine(string Reference, string TransferId, long AmountMinor, string Currency, DateTimeOffset BookedAt);

/// <summary>The provider refused for good (bad destination, not allowed, over a limit). Retrying cannot help.</summary>
public sealed class BankRejectedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>The provider could not be reached or answered 5xx or timed out. The request may or may not have been processed.</summary>
public sealed class BankUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Provider-neutral port for moving money out through a bank. The core never sees a provider's own types, so a real provider is one adapter away.
/// Creating a transfer twice with the same reference must return the same transfer.
/// </summary>
public interface IBankingProvider
{
    Task<BankTransfer> CreateTransferAsync(BankTransferRequest request, CancellationToken ct);

    Task<BankTransfer?> GetTransferAsync(string reference, CancellationToken ct);

    /// <summary>The bank's own record of every transfer it settled. This is the other side of reconciliation.</summary>
    Task<IReadOnlyList<BankStatementLine>> GetStatementAsync(CancellationToken ct);
}

public static class BankEventTypes
{
    public const string Created = "transfer.created";
    public const string Settled = "transfer.settled";
    public const string Failed = "transfer.failed";
}

/// <summary>A webhook from the provider. Delivery is at least once and in any order, so the id is what makes it safe to apply twice.</summary>
public sealed record BankEvent(string EventId, string Type, string Reference, string TransferId, long AmountMinor, string Currency, DateTimeOffset OccurredAt);
