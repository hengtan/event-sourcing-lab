using System.Globalization;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Application;
using Lab.Projections;
using Lab.SharedKernel;
using Lab.Web;

namespace Lab.Accounts.Api;

public static class AccountEndpoints
{
    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        var accounts = app.MapGroup("/accounts").WithTags("Accounts");

        accounts.MapPost("/", OpenAsync);
        accounts.MapPost("/{id:guid}/deposits", DepositAsync);
        accounts.MapPost("/{id:guid}/withdrawals", WithdrawAsync);
        accounts.MapPost("/{id:guid}/transfers-out", TransferOutAsync);

        accounts.MapGet("/{id:guid}", GetAsync);
        accounts.MapGet("/{id:guid}/ledger", GetLedgerAsync);
        accounts.MapGet("/{id:guid}/statement", GetStatementAsync);
        accounts.MapGet("/{id:guid}/spending/{month}", GetSpendingAsync);
        accounts.MapGet("/{id:guid}/balance-at", GetBalanceAtAsync);

        app.MapPost("/admin/projections/{name}/rebuild", RebuildAsync).WithTags("Admin");
        return app;
    }

    private static IResult NotFound(Guid id) =>
        Error.NotFound("aggregate.not_found", $"Account '{id}' was not found.").ToProblem();

    private static AccountResponse ToResponse(AccountView v) => new(v.AccountId, v.HolderId, v.Currency, v.Balance, v.Version);

    private static async Task<IResult> OpenAsync(
        OpenAccountRequest body, HttpRequest request, ICommandHandler<OpenAccountCommand, Guid> handler,
        IAccountLedger ledger, CancellationToken ct)
    {
        if (!request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        var result = await handler.HandleAsync(new OpenAccountCommand(body.HolderId, body.Currency, key), ct);
        if (result.IsFailure)
        {
            return result.Error.ToProblem();
        }

        var view = await ledger.GetAsync(result.Value, ct);
        return Results.Created($"/accounts/{result.Value}", view is null ? null : ToResponse(view));
    }

    private static async Task<IResult> DepositAsync(
        Guid id, MoneyRequest body, HttpRequest request, ICommandHandler<DepositCommand, Unit> handler,
        IAccountLedger ledger, CancellationToken ct)
    {
        if (!request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        return await RespondAsync(await handler.HandleAsync(new DepositCommand(id, body.Amount, key, body.Reference), ct), id, ledger, ct);
    }

    private static async Task<IResult> WithdrawAsync(
        Guid id, MoneyRequest body, HttpRequest request, ICommandHandler<WithdrawCommand, Unit> handler,
        IAccountLedger ledger, CancellationToken ct)
    {
        if (!request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        return await RespondAsync(await handler.HandleAsync(new WithdrawCommand(id, body.Amount, key, body.Reference), ct), id, ledger, ct);
    }

    private static async Task<IResult> TransferOutAsync(
        Guid id, TransferOutRequest body, ICommandHandler<TransferOutCommand, Unit> handler,
        IAccountLedger ledger, CancellationToken ct) =>
        await RespondAsync(
            await handler.HandleAsync(new TransferOutCommand(id, body.DestinationAccountId, body.Amount, body.Reference), ct), id, ledger, ct);

    /// <summary>Writes answer from the event store, so the caller always sees its own write.</summary>
    private static async Task<IResult> RespondAsync(Result<Unit> result, Guid id, IAccountLedger ledger, CancellationToken ct)
    {
        if (result.IsFailure)
        {
            return result.Error.ToProblem();
        }

        var view = await ledger.GetAsync(id, ct);
        return view is null ? NotFound(id) : Results.Ok(ToResponse(view));
    }

    private static async Task<IResult> GetAsync(Guid id, IAccountQueries queries, CancellationToken ct)
    {
        var view = await queries.GetAsync(id, ct);
        return view is null ? NotFound(id) : Results.Ok(ToResponse(view));
    }

    private static async Task<IResult> GetLedgerAsync(Guid id, IAccountLedger ledger, CancellationToken ct)
    {
        var view = await ledger.GetAsync(id, ct);
        return view is null ? NotFound(id) : Results.Ok(ToResponse(view));
    }

    private static async Task<IResult> GetStatementAsync(Guid id, IAccountQueries queries, CancellationToken ct)
    {
        var model = await queries.GetStatementAsync(id, ct);
        return model is null
            ? NotFound(id)
            : Results.Ok(new StatementResponse(
                id, model.Balance, [.. model.Statement.Select(l => new StatementLineResponse(l.Kind, l.Amount, l.At, l.Reference))]));
    }

    private static async Task<IResult> GetSpendingAsync(Guid id, string month, IAccountQueries queries, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return Error.Validation("spending.invalid_month", "Month must be yyyy-MM.").ToProblem();
        }

        var spending = await queries.GetSpendingAsync(id, month, ct);
        return Results.Ok(new SpendingResponse(id, month, spending?.Spent ?? 0m));
    }

    private static async Task<IResult> GetBalanceAtAsync(Guid id, DateTimeOffset at, IAccountLedger ledger, CancellationToken ct)
    {
        var result = await ledger.GetBalanceAtAsync(id, at, ct);
        return result is null ? NotFound(id) : Results.Ok(new BalanceAtResponse(id, at, result.Balance, result.EventsApplied));
    }

    private static async Task<IResult> RebuildAsync(
        string name, HttpRequest request, IConfiguration configuration, IProjectionRebuilder rebuilder, CancellationToken ct)
    {
        var expected = configuration["Admin:ApiKey"];
        if (string.IsNullOrEmpty(expected))
        {
            return Results.NotFound();
        }

        if (request.Headers["X-Admin-Key"] != expected)
        {
            return Results.Unauthorized();
        }

        if (!rebuilder.Names.Contains(name))
        {
            return Error.NotFound("projection.not_found", $"Unknown projection '{name}'.").ToProblem();
        }

        await rebuilder.RebuildAsync(name, ct);
        return Results.Accepted();
    }
}
