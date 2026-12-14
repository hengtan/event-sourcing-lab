using Lab.Transfers.Contracts;
using Lab.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Transfers.Host;

/// <summary>
/// Admission with a waiting room in front. Without the room, a full service answers a bare 503. With it, the caller gets a signed queue token
/// and a position instead, polls the room, and submits the same transfer with the token once it is released. A token admits only the transfer
/// it was issued for, only for the customer and tenant that got it, and only after release, so it can be neither forged, lent nor used to jump the line.
/// </summary>
public sealed class TransferGate(TransferAdmission admission, WaitingRoom room, QueueTokens tokens, WaitingRoomSettings settings, Func<string, long> weightOf, TimeProvider time)
{
    public const string HeaderName = "Queue-Token";
    public const string QueuedCode = "transfer_queued";
    public const string InvalidCode = "queue_token_invalid";
    public const string ExpiredCode = "queue_token_expired";
    public const string TokenField = "queueToken";
    public const string PositionField = "position";
    public const string QueuedField = "queued";
    public const string WaitField = "estimatedWaitSeconds";
    public const string ExpiresField = "expiresAt";

    public bool Enabled => settings.Enabled;

    /// <summary>Null admits the transfer. Anything else is the answer to send instead.</summary>
    public async Task<IResult?> CheckAsync(Guid transferId, string tenant, string customer, string? queueToken, CancellationToken ct)
    {
        if (await admission.AlreadyStartedAsync(transferId, ct))
        {
            return null;
        }

        if (!settings.Enabled)
        {
            return await admission.RefuseAsync(transferId, tenant, ct);
        }

        if (!string.IsNullOrEmpty(queueToken))
        {
            var (check, ticketId) = tokens.Read(queueToken, tenant, customer, time.GetUtcNow());
            if (check != TokenCheck.Valid)
            {
                return check == TokenCheck.Expired ? Expired() : Invalid();
            }

            var claim = room.TryClaim(ticketId, tenant, customer, transferId);
            return claim.Outcome switch
            {
                ClaimOutcome.Admit => null,
                ClaimOutcome.StillWaiting => Queued(claim.Ticket!, queueToken),
                ClaimOutcome.Gone => Expired(),
                _ => Invalid(),
            };
        }

        if (room.HeldFor(tenant, customer, transferId) is { } held)
        {
            var claim = room.TryClaim(held, tenant, customer, transferId);
            if (claim.Outcome == ClaimOutcome.Admit)
            {
                return null;
            }

            if (claim.Ticket is { } waiting)
            {
                return Queued(waiting, tokens.Issue(waiting.Id, waiting.ExpiresAt, tenant, customer));
            }
        }

        var (reservedGlobal, reservedTenant) = room.Reserved(tenant);
        if (room.Waiting == 0 && !await admission.IsFullAsync(tenant, reservedGlobal, reservedTenant, ct))
        {
            return null;
        }

        return room.Join(tenant, customer, transferId, weightOf(tenant)) is { } ticket
            ? Queued(ticket, tokens.Issue(ticket.Id, ticket.ExpiresAt, tenant, customer))
            : admission.Saturated();
    }

    public IResult Status(string? queueToken, string tenant, string customer)
    {
        if (!settings.Enabled)
        {
            return Expired();
        }

        var (check, ticketId) = tokens.Read(queueToken, tenant, customer, time.GetUtcNow());
        if (check != TokenCheck.Valid)
        {
            return check == TokenCheck.Expired ? Expired() : Invalid();
        }

        return room.Find(ticketId, tenant, customer) is { } ticket ? Results.Ok(ToResponse(ticket)) : Expired();
    }

    public WaitingRoomTicketResponse ToResponse(TicketView ticket) => new(
        ticket.State.ToString().ToLowerInvariant(), ticket.Position, ticket.Queued, (int)Math.Ceiling(ticket.EstimatedWait.TotalSeconds),
        settings.PollSeconds, ticket.ExpiresAt, ticket.SubmitBefore);

    private IResult Queued(TicketView ticket, string token) => LabRateLimiting.Retryable(
        StatusCodes.Status503ServiceUnavailable, QueuedCode,
        "Transfers are at capacity, so this one is in the waiting room. Nothing was started. Poll GET /transfers/waiting-room with the Queue-Token header and, once released, send the same request with the same Idempotency-Key and the Queue-Token header.",
        settings.PollSeconds,
        new Dictionary<string, object?>
        {
            [TokenField] = token,
            [PositionField] = ticket.Position,
            [QueuedField] = ticket.Queued,
            [WaitField] = (int)Math.Ceiling(ticket.EstimatedWait.TotalSeconds),
            [ExpiresField] = ticket.ExpiresAt,
        });

    private static IResult Invalid() => Results.Problem(
        title: InvalidCode, statusCode: StatusCodes.Status403Forbidden,
        detail: "The queue token is not valid for this caller and this transfer. Send the request without it to join the waiting room.");

    private static IResult Expired() => Results.Problem(
        title: ExpiredCode, statusCode: StatusCodes.Status410Gone,
        detail: "The queue ticket expired or is no longer held. Nothing was started; send the request without the token to join the waiting room again.");
}

/// <summary>
/// Releases the next batch of the waiting room every interval: as many tickets as fit under the global cap, never more than one batch, and per
/// tenant never more than fit under that tenant's cap. One process, one releaser, so the room is never released twice for the same free slot.
/// </summary>
public sealed class WaitingRoomReleaser(WaitingRoom room, TransferAdmission admission, WaitingRoomSettings settings, ILogger<WaitingRoomReleaser> logger) : BackgroundService
{
    public async Task<IReadOnlyList<Guid>> ReleaseOnceAsync(CancellationToken ct)
    {
        if (room.Waiting == 0)
        {
            return [];
        }

        var tenants = room.WaitingTenants();
        var free = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var tenant in tenants)
        {
            free[tenant] = await admission.FreeAsync(tenant, room.Reserved(tenant).Tenant, ct);
        }

        var budget = Math.Min(settings.BatchSize, await admission.FreeAsync(null, room.Reserved("").Global, ct));
        return budget > 0 ? room.Release(budget, free) : [];
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(settings.ReleaseInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await ReleaseOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Releasing the transfer waiting room failed; it will try again.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
