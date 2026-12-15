namespace Lab.Transfers.Host;

/// <summary>
/// The line in front of transfer admission. The in-memory room serves a single replica; the Redis room keeps one line shared by every replica.
/// Both order tickets the same way (weighted fair queuing across tenants) and give the same answers, so the gate and the releaser do not know which one runs.
/// </summary>
public interface IWaitingRoom
{
    Task<int> WaitingAsync(CancellationToken ct);

    Task<TicketView?> JoinAsync(string tenant, string customer, Guid transferId, long weight, CancellationToken ct);

    Task<TicketView?> FindAsync(Guid ticketId, string tenant, string customer, CancellationToken ct);

    Task<Guid?> HeldForAsync(string tenant, string customer, Guid transferId, CancellationToken ct);

    Task<Claim> TryClaimAsync(Guid ticketId, string tenant, string customer, Guid transferId, CancellationToken ct);

    Task<(int Global, int Tenant)> ReservedAsync(string tenant, CancellationToken ct);

    Task<IReadOnlyList<string>> WaitingTenantsAsync(CancellationToken ct);

    /// <summary>
    /// Releases at most batch tickets in fair order. globalFree and tenantFree are what fits under each cap counting open sagas only: the room
    /// subtracts the slots it already reserved in the same step, so two releasers running at once never hand out the same free slot twice.
    /// A waiting tenant missing from tenantFree is skipped this round.
    /// </summary>
    Task<IReadOnlyList<Guid>> ReleaseAsync(int batch, int globalFree, IReadOnlyDictionary<string, int> tenantFree, CancellationToken ct);
}

/// <summary>The shared line could not be reached. The gate falls back to the plain admission cap, which is never weaker than the room.</summary>
public sealed class WaitingRoomUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public static class WaitEstimate
{
    /// <summary>From the releases of the last minute when there were any, otherwise from one full batch per release interval. An estimate, never a promise.</summary>
    public static TimeSpan For(int position, int observed, DateTimeOffset? oldest, DateTimeOffset now, WaitingRoomSettings settings)
    {
        var perSecond = observed > 0 && oldest is { } since
            ? observed / Math.Max(1.0, (now - since).TotalSeconds + settings.ReleaseInterval.TotalSeconds)
            : settings.BatchSize / settings.ReleaseInterval.TotalSeconds;
        return TimeSpan.FromSeconds(Math.Ceiling(position / Math.Max(perSecond, 0.001)));
    }
}
