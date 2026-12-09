using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Application;
using Lab.SharedKernel;
using Lab.Web;

namespace Lab.Accounts.Api;

public static class AccountEndpoints
{
    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/accounts").WithTags("Accounts");

        group.MapPost("/", OpenAsync);
        group.MapGet("/{id:guid}", GetAsync);
        group.MapPost("/{id:guid}/deposits", DepositAsync);
        group.MapPost("/{id:guid}/withdrawals", WithdrawAsync);

        return app;
    }

    private static async Task<IResult> OpenAsync(
        OpenAccountRequest body,
        HttpRequest request,
        ICommandHandler<OpenAccountCommand, Guid> handler,
        IAccountReader reader,
        CancellationToken ct)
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

        var view = await reader.GetAsync(result.Value, ct);
        return Results.Created($"/accounts/{result.Value}", view is null ? null : ToResponse(view));
    }

    private static async Task<IResult> GetAsync(Guid id, IAccountReader reader, CancellationToken ct)
    {
        var view = await reader.GetAsync(id, ct);
        return view is null
            ? Error.NotFound("aggregate.not_found", $"Account '{id}' was not found.").ToProblem()
            : Results.Ok(ToResponse(view));
    }

    private static async Task<IResult> DepositAsync(
        Guid id,
        MoneyRequest body,
        HttpRequest request,
        ICommandHandler<DepositCommand, Unit> handler,
        IAccountReader reader,
        CancellationToken ct)
    {
        if (!request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        var result = await handler.HandleAsync(new DepositCommand(id, body.Amount, key), ct);
        return await RespondAsync(result, id, reader, ct);
    }

    private static async Task<IResult> WithdrawAsync(
        Guid id,
        MoneyRequest body,
        HttpRequest request,
        ICommandHandler<WithdrawCommand, Unit> handler,
        IAccountReader reader,
        CancellationToken ct)
    {
        if (!request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        var result = await handler.HandleAsync(new WithdrawCommand(id, body.Amount, key), ct);
        return await RespondAsync(result, id, reader, ct);
    }

    private static async Task<IResult> RespondAsync(Result<Unit> result, Guid id, IAccountReader reader, CancellationToken ct)
    {
        if (result.IsFailure)
        {
            return result.Error.ToProblem();
        }

        var view = await reader.GetAsync(id, ct);
        return view is null
            ? Error.NotFound("aggregate.not_found", $"Account '{id}' was not found.").ToProblem()
            : Results.Ok(ToResponse(view));
    }

    private static AccountResponse ToResponse(AccountView v) =>
        new(v.AccountId, v.HolderId, v.Currency, v.Balance, v.Version);
}
