using Lab.Auth;
using Lab.Ledger.Application;
using Lab.Ledger.Contracts;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Lab.Web;

namespace Lab.Ledger.Api;

public static partial class LedgerEndpoints
{
    private static void MapOpsEndpoints(IEndpointRouteBuilder app)
    {
        var ops = app.MapGroup("/ops").WithTags("Operations").RequireStaff().AddEndpointFilter(AdmitCallerTenant).ProducesProblem(StatusCodes.Status403Forbidden);
        ops.MapPost("/reconciliations", RunReconciliationAsync).WithName("runReconciliation").RequiresIdempotencyKey()
            .Produces<ReconciliationResponse>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        ops.MapGet("/summary", OpsSummaryAsync).WithName("getOpsSummary").Produces<OpsSummaryResponse>();
        ops.MapGet("/items", ListOpsItemsAsync).WithName("listOpsItems").Produces<IReadOnlyList<OpsItemResponse>>().ProducesProblem(StatusCodes.Status400BadRequest);
        ops.MapGet("/items/{id:guid}", GetOpsItemAsync).WithName("getOpsItem").Produces<OpsItemResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        ops.MapPost("/items/{id:guid}/assign", AssignOpsItemAsync).WithName("assignOpsItem").RequiresIdempotencyKey()
            .Produces<OpsItemResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status400BadRequest);
        ops.MapPost("/items/{id:guid}/resolve", ResolveOpsItemAsync).WithName("resolveOpsItem").RequiresIdempotencyKey()
            .Produces<OpsItemResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
    }

    private static OpsItemResponse Map(OpsItem i, DateTimeOffset now) =>
        new(i.Id, i.TenantId, i.Kind, i.Subject, i.Detail, i.OpenedAt, i.DueAt, i.Owner, i.Status.ToString(), i.Resolution, i.ResolvedAt, i.IsOverdue(now), i.Version,
            [.. i.History.Select(h => new OpsHistoryResponse(h.At, h.Actor, h.Action, h.Note))]);

    private static async Task<IResult> RunReconciliationAsync(RunReconciliationRequest body, HttpContext http, ReconciliationService service, CancellationToken ct)
    {
        if (!http.Request.TryGetIdempotencyKey(out _))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        if (string.IsNullOrWhiteSpace(body.Currency) || body.Currency.Length != 3)
        {
            return Error.Validation("ops.currency_invalid", "Currency must be a three-letter code.").ToProblem();
        }

        try
        {
            var report = await service.RunAsync(TenantOf(http.User), body.Currency.ToUpperInvariant(), ct);
            return Results.Ok(new ReconciliationResponse(
                report.TenantId, report.Currency, report.BankLines, report.BookLines, report.Opened, report.AutoResolved, report.At,
                [.. report.Divergences.Select(d => new DivergenceResponse(d.Kind.ToString(), d.Subject, d.Detail, d.BookMinor, d.BankMinor))]));
        }
        catch (Lab.Banking.BankNotConfiguredException)
        {
            return Error.BusinessRule("bank.not_configured", "No bank is configured for this tenant, so there is no statement to compare.").ToProblem();
        }
        catch (Lab.Banking.BankUnavailableException)
        {
            return Error.Failure("bank.unavailable", "The bank could not be reached, so nothing was compared. Try again shortly.").ToProblem(StatusCodes.Status503ServiceUnavailable);
        }
        catch (Lab.Banking.BankOutcomeUnknownException)
        {
            return Error.Failure("bank.statement_unreadable", "The bank answered a statement that could not be read, so nothing was compared or closed. The case is in the ops queue.")
                .ToProblem(StatusCodes.Status502BadGateway);
        }
    }

    private static async Task<IResult> OpsSummaryAsync(HttpContext http, OpsService ops, CancellationToken ct)
    {
        var s = await ops.SummaryAsync(TenantOf(http.User), ct);
        return Results.Ok(new OpsSummaryResponse(s.Open, s.InProgress, s.Overdue, s.Resolved, s.ResolvedInTime));
    }

    private static async Task<IResult> ListOpsItemsAsync(string? status, HttpContext http, IOpsStore store, TimeProvider time, CancellationToken ct)
    {
        OpsStatus? filter = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!Enum.TryParse<OpsStatus>(status, true, out var parsed))
            {
                return Error.Validation("ops.status_invalid", "Status must be Open, InProgress or Resolved.").ToProblem();
            }

            filter = parsed;
        }

        var now = time.GetUtcNow();
        return Results.Ok((await store.ListAsync(TenantOf(http.User), filter, ct)).Select(i => Map(i, now)).ToList());
    }

    private static async Task<IResult> GetOpsItemAsync(Guid id, HttpContext http, IOpsStore store, TimeProvider time, CancellationToken ct) =>
        await store.GetAsync(id, ct) is { } item && item.TenantId == TenantOf(http.User) ? Results.Ok(Map(item, time.GetUtcNow())) : OpsErrors.NotFound.ToProblem();

    private static async Task<IResult> AssignOpsItemAsync(
        Guid id, AssignOpsItemRequest body, HttpContext http, OpsService ops, IOpsStore store, TimeProvider time, CancellationToken ct)
    {
        if (!http.Request.TryGetIdempotencyKey(out _))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        if (await store.GetAsync(id, ct) is not { } item || item.TenantId != TenantOf(http.User))
        {
            return OpsErrors.NotFound.ToProblem();
        }

        var result = await ops.AssignAsync(id, body.Owner, Actor(http), ct);
        return result.IsFailure ? result.Error.ToProblem() : Results.Ok(Map(result.Value, time.GetUtcNow()));
    }

    private static async Task<IResult> ResolveOpsItemAsync(
        Guid id, ResolveOpsItemRequest body, HttpContext http, OpsService ops, IOpsStore store, TimeProvider time, CancellationToken ct)
    {
        if (!http.Request.TryGetIdempotencyKey(out _))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        if (await store.GetAsync(id, ct) is not { } item || item.TenantId != TenantOf(http.User))
        {
            return OpsErrors.NotFound.ToProblem();
        }

        var result = await ops.ResolveAsync(id, body.Resolution, Actor(http), ct);
        return result.IsFailure ? result.Error.ToProblem() : Results.Ok(Map(result.Value, time.GetUtcNow()));
    }

    private static string Actor(HttpContext http) => http.User.Subject() ?? "unknown";
}
