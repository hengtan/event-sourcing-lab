using System.Security.Claims;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Auth;
using Lab.SharedKernel;
using Lab.Web;

namespace Lab.Accounts.Api;

public static class StatementExportEndpoints
{
    public static IEndpointRouteBuilder MapStatementExportEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/accounts/{id:guid}/statement-exports", CreateAsync).WithTags("Accounts").WithName("createStatementExport").RequireCustomer()
            .RequiresIdempotencyKey().WhenLimitStoreUnavailable(LimitStoreFailMode.Closed)
            .Produces<StatementExportResponse>(StatusCodes.Status202Accepted).ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapGet("/statement-exports/{id:guid}", GetAsync).WithTags("Accounts").WithName("getStatementExport").RequireCustomer()
            .Produces<StatementExportResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return app;
    }

    /// <summary>
    /// Owner and tenant scoped like the account itself, with one difference: another customer's account answers 404 here, not 403,
    /// because an export id or an account id that is not yours should not even confirm that it exists.
    /// </summary>
    private static bool Visible(ClaimsPrincipal user, IConfiguration configuration, string tenantId, Guid holderId) =>
        user.TenantAllows(configuration, tenantId) && (user.IsStaff() || user.MayActFor(configuration, holderId));

    private static async Task<IResult> CreateAsync(
        Guid id, CreateStatementExportRequest body, HttpRequest request, ClaimsPrincipal user, IConfiguration configuration,
        IAccountLedger ledger, StatementExports exports, CancellationToken ct)
    {
        if (!request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        if (!exports.Available)
        {
            return StatementExportErrors.Unavailable.ToProblem();
        }

        var account = await ledger.GetAsync(id, ct);
        if (account is null || !Visible(user, configuration, account.TenantId, account.HolderId))
        {
            return Error.NotFound("aggregate.not_found", $"Account '{id}' was not found.").ToProblem();
        }

        var job = await exports.RequestAsync(
            new StatementExportRequest(id, account.TenantId, account.HolderId, account.Version, key, body.From, body.To, body.Format), ct);
        if (job.IsFailure)
        {
            return job.Error.ToProblem();
        }

        var view = await exports.GetAsync(job.Value.Id, ct);
        return Results.Accepted($"/statement-exports/{job.Value.Id}", ToResponse(view!));
    }

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal user, IConfiguration configuration, StatementExports exports, CancellationToken ct)
    {
        if (!exports.Available)
        {
            return StatementExportErrors.Unavailable.ToProblem();
        }

        var view = await exports.GetAsync(id, ct);
        return view is null || !Visible(user, configuration, view.Job.TenantId, view.Job.HolderId)
            ? Error.NotFound("export.not_found", $"Statement export '{id}' was not found.").ToProblem()
            : Results.Ok(ToResponse(view));
    }

    private static StatementExportResponse ToResponse(StatementExportView v) => new(
        v.Job.Id, v.Job.AccountId, v.Status, v.Job.Format, v.Job.From, v.Job.To, v.Job.CreatedAt, v.Job.Attempts,
        v.Job.Rows, v.Job.Bytes, v.Job.ReadyAt, v.DownloadUrl?.AbsoluteUri, v.DownloadExpiresAt, v.ExpiresAt,
        v.Status == StatementExportStatus.Failed && v.Job.ErrorCode is { } code ? new StatementExportErrorResponse(code, v.Job.ErrorMessage ?? code) : null);
}
