namespace Lab.Movements.Domain;

public sealed record Account(string TenantId, string AccountId, string Holder);

/// <summary>One line of an account statement. The amount is signed long minor units: a credit is positive, a debit negative.</summary>
public sealed record Movement(long Sequence, string TenantId, string AccountId, DateTimeOffset OccurredAt, long AmountMinor, string Description, string? TransferId);

public sealed record Transfer(string TransferId, string TenantId, string From, string To, long AmountMinor, DateTimeOffset OccurredAt, string IdempotencyKey);

public enum TransferOutcome
{
    Created,
    Replayed,
    AccountMissing,
    InsufficientFunds,
    KeyReused,
}

public sealed record TransferResult(TransferOutcome Outcome, Transfer? Transfer);
