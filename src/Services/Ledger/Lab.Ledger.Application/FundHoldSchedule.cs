namespace Lab.Ledger.Application;

/// <summary>
/// One hold the expiry worker must look at once its due time passes. It carries everything the placement knew, so a hold whose money was
/// set aside but whose event never landed (a crash in between) can still be recorded and then expired from this row alone.
/// </summary>
public sealed record FundHoldDue(
    Guid HoldId, string TenantId, Guid CustomerId, string Currency, long Amount, string Merchant, DateTimeOffset PlacedAt, DateTimeOffset DueAt);

public static class FundHoldOutcomes
{
    public const string Captured = "captured";
    public const string Released = "released";
    public const string Expired = "expired";
    public const string NeverPlaced = "never_placed";
}

/// <summary>
/// The durable due time of every hold. It is written before any money moves, survives a restart and is shared by every replica. Claiming takes
/// a lease so two replicas rarely work on the same row; when they do, the book still lets only one close the hold.
/// </summary>
public interface IFundHoldSchedule
{
    Task ScheduleAsync(FundHoldDue due, CancellationToken ct);

    Task<IReadOnlyList<FundHoldDue>> ClaimDueAsync(DateTimeOffset now, int max, TimeSpan lease, CancellationToken ct);

    Task CloseAsync(Guid holdId, string outcome, DateTimeOffset now, CancellationToken ct);

    /// <summary>Opens again a row the worker closed as never placed, for a placement that was only slow. A row closed for any other reason stays closed.</summary>
    Task ReopenAsync(Guid holdId, CancellationToken ct);
}
