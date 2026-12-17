using Lab.Application;
using Lab.Auth;
using Lab.Ledger.Application;
using Lab.Ledger.Contracts;
using Lab.SharedKernel;
using Lab.Web;

namespace Lab.Ledger.Api;

public static partial class LedgerEndpoints
{
    private static void MapFundHoldEndpoints(IEndpointRouteBuilder app)
    {
        var holds = app.MapGroup("/fund-holds").WithTags("Fund holds").RequireCustomer().AddEndpointFilter(AdmitCallerTenant).ProducesProblem(StatusCodes.Status403Forbidden);
        holds.MapPost("/", PlaceFundHoldAsync).WithName("placeFundHold").RequiresIdempotencyKey().WithDurableIdempotency()
            .Produces<FundHoldResponse>(StatusCodes.Status201Created).ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status409Conflict);
        holds.MapGet("/{id:guid}", GetFundHoldAsync).WithName("getFundHold")
            .Produces<FundHoldResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        holds.MapPost("/{id:guid}/capture", (Guid id, CaptureFundHoldRequest body, HttpContext http, ICommandHandler<CaptureFundHoldCommand, Unit> h, ILedgerQueries q, IConfiguration c, CancellationToken ct) =>
                FundHoldStepAsync(id, http, q, c, staffOnly: true, KeyedSteps.CaptureFundHold(body.AmountMinor), key => h.HandleAsync(new CaptureFundHoldCommand(id, body.AmountMinor, key), ct), ct))
            .WithName("captureFundHold").RequiresIdempotencyKey().WithDurableIdempotency().Produces<FundHoldResponse>().ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        holds.MapPost("/{id:guid}/release", (Guid id, HttpContext http, ICommandHandler<ReleaseFundHoldCommand, Unit> h, ILedgerQueries q, IConfiguration c, CancellationToken ct) =>
                FundHoldStepAsync(id, http, q, c, staffOnly: false, KeyedSteps.ReleaseFundHold, key => h.HandleAsync(new ReleaseFundHoldCommand(id, key), ct), ct))
            .WithName("releaseFundHold").RequiresIdempotencyKey().WithDurableIdempotency().Produces<FundHoldResponse>().ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> PlaceFundHoldAsync(
        PlaceFundHoldRequest body, HttpContext http, ICommandHandler<PlaceFundHoldCommand, Guid> handler, ILedgerQueries queries, IConfiguration configuration, CancellationToken ct)
    {
        if (!http.Request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        var tenant = TenantOf(http.User);
        if (Guard(http, configuration, tenant, body.CustomerId) is { } refused)
        {
            return refused;
        }

        var result = await handler.HandleAsync(
            new PlaceFundHoldCommand(tenant, body.CustomerId, body.Currency, body.AmountMinor, body.Merchant, body.ExpiresInSeconds, key), ct);
        return result.IsFailure
            ? result.Error.ToProblem()
            : Results.Created($"/fund-holds/{result.Value}", await queries.FundHoldAsync(result.Value, KeyedSteps.PlaceFundHold, key, ct));
    }

    private static async Task<IResult> GetFundHoldAsync(Guid id, HttpContext http, ILedgerQueries queries, IConfiguration configuration, CancellationToken ct)
    {
        var view = await queries.FundHoldAsync(id, ct);
        return view is null ? NotFound("Fund hold", id) : Guard(http, configuration, view.TenantId, view.CustomerId) ?? Results.Ok(view);
    }

    /// <summary>A step answers with the hold as this key's own event left it, so a retry after a crash says what the first answer would have said.</summary>
    private static async Task<IResult> FundHoldStepAsync(
        Guid id, HttpContext http, ILedgerQueries queries, IConfiguration configuration, bool staffOnly, KeyedStep effect, Func<string, Task<Result<Unit>>> step,
        CancellationToken ct)
    {
        if (!http.Request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        var view = await queries.FundHoldAsync(id, ct);
        if (view is null)
        {
            return NotFound("Fund hold", id);
        }

        if (Guard(http, configuration, view.TenantId, view.CustomerId) is { } refused)
        {
            return refused;
        }

        if (staffOnly && configuration.IsEnabled() && !Privileged(http.User))
        {
            return Error.Forbidden("ledger.forbidden", "Only the bank or the merchant's acquirer can capture a hold.").ToProblem();
        }

        var result = await step(key);
        return result.IsFailure ? result.Error.ToProblem() : Results.Ok(await queries.FundHoldAsync(id, effect, key, ct));
    }
}
