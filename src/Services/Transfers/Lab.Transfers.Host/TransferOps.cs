using System.Security.Claims;
using Lab.Auth;
using Lab.Sagas;
using Lab.Sagas.Postgres;
using Lab.SharedKernel;
using Lab.Transfers.Application;
using Lab.Transfers.Contracts;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Transfers.Host;

/// <summary>
/// What staff can see and do about transfers that stopped: the money in transit, the attention queue of parked transfers and the two ways out of
/// it, resume from where the saga stopped or compensate. Every route is staff only and answers for the caller's tenant alone. The two actions are
/// audited and idempotent: the same Idempotency-Key answers the same thing again and changes nothing more. None of this is offered to the agent
/// tools, which only read.
/// </summary>
public static class TransferOps
{
    public const int MaxReasonLength = 500;

    private const int TransitReadLimit = 5000;

    public static void MapTransferOps(this IEndpointRouteBuilder app)
    {
        var ops = app.MapGroup("/ops/transfers").WithTags("Operations").RequireStaff().ProducesProblem(StatusCodes.Status403Forbidden);
        ops.MapGet("/in-transit", MoneyInTransitAsync).WithName("getMoneyInTransit").Produces<MoneyInTransitResponse>();
        ops.MapGet("/attention", ListAttentionAsync).WithName("listTransferAttention")
            .Produces<IReadOnlyList<TransferAttentionResponse>>().ProducesProblem(StatusCodes.Status400BadRequest);
        ops.MapGet("/attention/{id:guid}", GetAttentionAsync).WithName("getTransferAttention")
            .Produces<TransferAttentionResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        ops.MapPost("/attention/{id:guid}/assign", AssignAsync).WithName("assignTransferAttention").RequiresIdempotencyKey()
            .Produces<TransferAttentionResponse>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        ops.MapPost("/{id:guid}/resume", (Guid id, TransferStaffActionRequest body, HttpContext http, TransferOpsStore store,
                SagaOrchestrator<TransferContext> orchestrator, CancellationToken ct) => ActAsync(id, StaffActionKind.Resume, body, http, store, orchestrator, ct))
            .WithName("resumeTransfer").RequiresIdempotencyKey()
            .Produces<TransferStaffActionResponse>(StatusCodes.Status202Accepted).ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        ops.MapPost("/{id:guid}/compensate", (Guid id, TransferStaffActionRequest body, HttpContext http, TransferOpsStore store,
                SagaOrchestrator<TransferContext> orchestrator, CancellationToken ct) => ActAsync(id, StaffActionKind.Compensate, body, http, store, orchestrator, ct))
            .WithName("compensateTransfer").RequiresIdempotencyKey()
            .Produces<TransferStaffActionResponse>(StatusCodes.Status202Accepted).ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        ops.MapGet("/{id:guid}/actions", ActionsAsync).WithName("listTransferStaffActions")
            .Produces<IReadOnlyList<TransferStaffActionRecordResponse>>();
    }

    public static string TenantOf(ClaimsPrincipal user) => TransferContexts.NormalizeTenant(user.Tenant());

    private static string Actor(ClaimsPrincipal user) => user.Subject() ?? "unknown";

    private static async Task<IResult> MoneyInTransitAsync(
        HttpContext http, PostgresSagaStateStore sagas, SagaOrchestrator<TransferContext> orchestrator, TimeProvider time, CancellationToken ct)
    {
        var tenant = TenantOf(http.User);
        var read = await sagas.ListUnsettledAsync(orchestrator.Definition, tenant, TransitReadLimit, ct);
        var report = MoneyInTransit.From(orchestrator.Definition, tenant, read, time.GetUtcNow(), read.Count >= TransitReadLimit);
        return Results.Ok(new MoneyInTransitResponse(
            report.TenantId, report.AsOf, report.Transfers, report.OldestAgeSeconds,
            [.. report.Totals.Select(t => new MoneyInTransitTotalResponse(t.Currency, t.AmountMinor, t.Transfers))],
            [.. report.Buckets.Select(b => new MoneyInTransitBucketResponse(b.Bucket, b.Currency, b.AmountMinor, b.Transfers))],
            [.. report.Lines.Select(l => new MoneyInTransitLineResponse(l.TransferId, l.Status, l.Parked, l.Currency, l.AmountMinor, l.Since, l.AgeSeconds, l.Bucket))],
            report.Truncated));
    }

    private static async Task<IResult> ListAttentionAsync(
        string? status, HttpContext http, TransferOpsStore store, PostgresSagaStateStore sagas, TimeProvider time, CancellationToken ct)
    {
        AttentionStatus? filter = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!Enum.TryParse<AttentionStatus>(status, true, out var parsed) || !Enum.IsDefined(parsed))
            {
                return AttentionErrors.StatusInvalid.ToProblem();
            }

            filter = parsed;
        }

        var now = time.GetUtcNow();
        var found = new List<TransferAttentionResponse>();
        foreach (var item in await store.ListAsync(TenantOf(http.User), filter, ct))
        {
            found.Add(TransferOpsStore.Map(item, await StatusOfAsync(sagas, item.TransferId, ct), now));
        }

        return Results.Ok(found);
    }

    private static async Task<IResult> GetAttentionAsync(
        Guid id, HttpContext http, TransferOpsStore store, PostgresSagaStateStore sagas, TimeProvider time, CancellationToken ct) =>
        await store.GetAsync(id, ct) is { } item && item.TenantId == TenantOf(http.User)
            ? Results.Ok(TransferOpsStore.Map(item, await StatusOfAsync(sagas, id, ct), time.GetUtcNow()))
            : AttentionErrors.NotFound.ToProblem();

    private static async Task<IResult> AssignAsync(
        Guid id, AssignTransferAttentionRequest body, HttpContext http, TransferOpsStore store, PostgresSagaStateStore sagas, TimeProvider time,
        CancellationToken ct)
    {
        if (!http.Request.TryGetIdempotencyKey(out _))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (await store.GetAsync(id, ct) is not { } item || item.TenantId != TenantOf(http.User))
            {
                return AttentionErrors.NotFound.ToProblem();
            }

            var now = time.GetUtcNow();
            var assigned = item.Assign(body.Owner?.Trim() ?? string.Empty, Actor(http.User), now);
            if (assigned.IsFailure)
            {
                return assigned.Error.ToProblem();
            }

            if (assigned.Value.Version == item.Version || await store.TryReplaceAsync(assigned.Value, item.Version, ct))
            {
                return Results.Ok(TransferOpsStore.Map(assigned.Value, await StatusOfAsync(sagas, id, ct), now));
            }
        }

        return Error.Conflict("ops.concurrent_update", "The item changed while it was being assigned. Read it again and retry.").ToProblem();
    }

    private static async Task<IResult> ActAsync(
        Guid id, StaffActionKind kind, TransferStaffActionRequest body, HttpContext http, TransferOpsStore store,
        SagaOrchestrator<TransferContext> orchestrator, CancellationToken ct)
    {
        if (!http.Request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        var reason = body.Reason?.Trim() ?? string.Empty;
        if (reason.Length is 0 or > MaxReasonLength)
        {
            return AttentionErrors.ReasonRequired.ToProblem();
        }

        var answer = await store.ActAsync(new StaffActionRequest(TenantOf(http.User), Actor(http.User), key, id, kind, reason), orchestrator, ct);
        if (answer.Replayed)
        {
            LabMetrics.IdempotencyHit(kind == StaffActionKind.Resume ? "resumeTransfer" : "compensateTransfer", "replayed");
            IdempotencyScope.MarkReplayed();
        }

        return answer.Accepted is { } accepted
            ? Results.Accepted($"/ops/transfers/attention/{id}", accepted)
            : (answer.Refused ?? SagaErrors.NotParked).ToProblem(answer.Status);
    }

    private static async Task<IResult> ActionsAsync(Guid id, HttpContext http, TransferOpsStore store, CancellationToken ct) =>
        Results.Ok((await store.ListActionsAsync(TenantOf(http.User), id, ct))
            .Select(a => new TransferStaffActionRecordResponse(a.Action, a.Actor, a.Reason, a.At, a.Status, a.ErrorCode, a.IdempotencyKey)).ToList());

    private static async Task<SagaStatus> StatusOfAsync(PostgresSagaStateStore sagas, Guid id, CancellationToken ct) =>
        (await sagas.LoadAsync(id, ct))?.Status ?? SagaStatus.NeedsAttention;
}

/// <summary>
/// Keeps the attention queue in step with the sagas. A saga parked in NeedsAttention gets an item (or its item follows it when it parks again),
/// an item whose saga finished closes, and the gauges report how many sagas are parked, how many hold money in transit and how old the oldest
/// is. The gauges stay up for as long as the condition lasts, which is what lets an alert fire for as long as money is stuck. Every replica runs
/// it; the compare-and-set on each item keeps two of them from writing over each other.
/// </summary>
/// <summary>What one sweep of the attention queue counted, exactly as it is handed to the saga gauges that the alerts read.</summary>
public sealed record TransferWatch(int Parked, int Unsettled, double OldestUnsettledAgeSeconds);

public sealed class TransferAttentionMonitor(
    SagaOrchestrator<TransferContext> orchestrator, PostgresSagaStateStore sagas, TransferOpsStore ops, TimeProvider time, IConfiguration configuration,
    ILogger<TransferAttentionMonitor> logger) : BackgroundService
{
    private const int Batch = 500;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var every = TimeSpan.FromMilliseconds(Math.Max(10, configuration.GetValue("Transfers:Attention:SweepMillis", 5000)));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The transfer attention monitor failed; it will look again.");
            }

            try
            {
                await Task.Delay(every, time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Opens an item for every newly parked transfer, follows the ones that parked again, closes the items whose transfer finished, and reports
    /// what it counted to the saga gauges.
    /// </summary>
    public async Task<TransferWatch> SweepAsync(CancellationToken ct)
    {
        var definition = orchestrator.Definition;
        var now = time.GetUtcNow();
        foreach (var saga in await sagas.ListParkedAsync(definition.Name, Batch, ct))
        {
            if (ParkedTransfer.Describe(definition, saga) is not { } parked)
            {
                continue;
            }

            if (await ops.GetAsync(saga.Id, ct) is not { } item)
            {
                if (await ops.TryInsertAsync(AttentionItem.Open(parked, now), ct))
                {
                    logger.LogWarning(
                        "Transfer {TransferId} of tenant {TenantId} parked in NeedsAttention on {Step}; an attention item is open. {Detail}",
                        parked.TransferId, parked.TenantId, parked.Step, parked.Detail);
                }
            }
            else if (item.IsBehind(parked))
            {
                await ops.TryReplaceAsync(item.ParkedAgain(parked, now), item.Version, ct);
            }
        }

        foreach (var item in await ops.ListUnresolvedAsync(Batch, ct))
        {
            if (await sagas.LoadAsync(item.TransferId, ct) is { Status: SagaStatus.Completed or SagaStatus.Compensated } finished)
            {
                await ops.TryReplaceAsync(item.Close(finished.Status, now), item.Version, ct);
            }
        }

        var unsettled = await sagas.CountUnsettledAsync(definition, ct);
        var watch = new TransferWatch(
            await sagas.CountParkedAsync(definition.Name, ct), unsettled.Count,
            unsettled.OldestSince is { } since ? Math.Max(0, (now - since).TotalSeconds) : 0);
        LabMetrics.SagaWatched(definition.Name, watch.Parked, watch.Unsettled, watch.OldestUnsettledAgeSeconds);
        return watch;
    }
}
