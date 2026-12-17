using System.Security.Claims;
using Lab.Application;
using Lab.Auth;
using Lab.Ledger.Application;
using Lab.Ledger.Contracts;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.SharedKernel;
using Lab.Tenancy;
using Lab.Web;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Lab.Ledger.Api;

public static partial class LedgerEndpoints
{
    public static IEndpointRouteBuilder MapLedgerEndpoints(this IEndpointRouteBuilder app)
    {
        var wallets = app.MapGroup("/wallets").WithTags("Wallets").RequireCustomer().AddEndpointFilter(AdmitCallerTenant).ProducesProblem(StatusCodes.Status403Forbidden);
        wallets.MapPost("/fund", FundAsync).WithName("fundWallet").RequiresIdempotencyKey().WithDurableIdempotency()
            .Produces<WalletResponse>(StatusCodes.Status201Created).ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status409Conflict);
        wallets.MapGet("/{customerId:guid}/{currency}", WalletAsync).WithName("getWallet")
            .Produces<WalletResponse>().ProducesProblem(StatusCodes.Status403Forbidden);
        wallets.MapGet("/{customerId:guid}/{currency}/statement", StatementAsync).WithName("getWalletStatement")
            .Produces<JournalsResponse>().ProducesProblem(StatusCodes.Status403Forbidden);

        var deposits = app.MapGroup("/deposits").WithTags("Term deposits").RequireCustomer().AddEndpointFilter(AdmitCallerTenant).ProducesProblem(StatusCodes.Status403Forbidden);
        deposits.MapPost("/", OpenDepositAsync).WithName("openDeposit").RequiresIdempotencyKey().WithDurableIdempotency()
            .Produces<DepositResponse>(StatusCodes.Status201Created).ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status409Conflict);
        deposits.MapGet("/{id:guid}", GetDepositAsync).WithName("getDeposit")
            .Produces<DepositResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        deposits.MapPost("/{id:guid}/advance", (Guid id, HttpContext http, ICommandHandler<AdvanceDepositCommand, Unit> h, ILedgerQueries q, IConfiguration c, CancellationToken ct) =>
                DepositStepAsync(id, http, q, c, KeyedSteps.AdvanceDeposit, key => h.HandleAsync(new AdvanceDepositCommand(id, key), ct), ct))
            .WithName("advanceDeposit").RequiresIdempotencyKey().WithDurableIdempotency().ProducesProblem(StatusCodes.Status400BadRequest).Produces<DepositResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        deposits.MapPost("/{id:guid}/redeem", (Guid id, HttpContext http, ICommandHandler<RedeemDepositCommand, Unit> h, ILedgerQueries q, IConfiguration c, CancellationToken ct) =>
                DepositStepAsync(id, http, q, c, KeyedSteps.RedeemDeposit, key => h.HandleAsync(new RedeemDepositCommand(id, key), ct), ct))
            .WithName("redeemDeposit").RequiresIdempotencyKey().WithDurableIdempotency().ProducesProblem(StatusCodes.Status400BadRequest).Produces<DepositResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        deposits.MapPost("/{id:guid}/cancel", (Guid id, HttpContext http, ICommandHandler<CancelDepositCommand, Unit> h, ILedgerQueries q, IConfiguration c, CancellationToken ct) =>
                DepositStepAsync(id, http, q, c, KeyedSteps.CancelDeposit, key => h.HandleAsync(new CancelDepositCommand(id, key), ct), ct))
            .WithName("cancelDeposit").RequiresIdempotencyKey().WithDurableIdempotency().ProducesProblem(StatusCodes.Status400BadRequest).Produces<DepositResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);

        var cards = app.MapGroup("/card-payments").WithTags("Card payments").RequireCustomer().AddEndpointFilter(AdmitCallerTenant).ProducesProblem(StatusCodes.Status403Forbidden);
        cards.MapPost("/", AuthorizeCardAsync).WithName("authorizeCardPayment").RequiresIdempotencyKey().WithDurableIdempotency()
            .Produces<CardPaymentResponse>(StatusCodes.Status201Created).ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status409Conflict);
        cards.MapGet("/{id:guid}", GetCardAsync).WithName("getCardPayment")
            .Produces<CardPaymentResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        cards.MapPost("/{id:guid}/capture", (Guid id, CaptureCardRequest body, HttpContext http, ICommandHandler<CaptureCardCommand, Unit> h, ILedgerQueries q, IConfiguration c, CancellationToken ct) =>
                CardStepAsync(id, http, q, c, staffOnly: true, KeyedSteps.CaptureCard(body.AmountMinor), key => h.HandleAsync(new CaptureCardCommand(id, body.AmountMinor, key), ct), ct))
            .WithName("captureCardPayment").RequiresIdempotencyKey().WithDurableIdempotency().ProducesProblem(StatusCodes.Status400BadRequest).Produces<CardPaymentResponse>().ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        cards.MapPost("/{id:guid}/settle", (Guid id, HttpContext http, ICommandHandler<SettleCardCommand, Unit> h, ILedgerQueries q, IConfiguration c, CancellationToken ct) =>
                CardStepAsync(id, http, q, c, staffOnly: true, KeyedSteps.SettleCard, key => h.HandleAsync(new SettleCardCommand(id, key), ct), ct))
            .WithName("settleCardPayment").RequiresIdempotencyKey().WithDurableIdempotency().ProducesProblem(StatusCodes.Status400BadRequest).Produces<CardPaymentResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        cards.MapPost("/{id:guid}/reverse", (Guid id, HttpContext http, ICommandHandler<ReverseCardCommand, Unit> h, ILedgerQueries q, IConfiguration c, CancellationToken ct) =>
                CardStepAsync(id, http, q, c, staffOnly: false, KeyedSteps.ReverseCard, key => h.HandleAsync(new ReverseCardCommand(id, key), ct), ct))
            .WithName("reverseCardPayment").RequiresIdempotencyKey().WithDurableIdempotency().ProducesProblem(StatusCodes.Status400BadRequest).Produces<CardPaymentResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        cards.MapPost("/{id:guid}/refund", (Guid id, HttpContext http, ICommandHandler<RefundCardCommand, Unit> h, ILedgerQueries q, IConfiguration c, CancellationToken ct) =>
                CardStepAsync(id, http, q, c, staffOnly: true, KeyedSteps.RefundCard, key => h.HandleAsync(new RefundCardCommand(id, key), ct), ct))
            .WithName("refundCardPayment").RequiresIdempotencyKey().WithDurableIdempotency().ProducesProblem(StatusCodes.Status400BadRequest).Produces<CardPaymentResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);

        MapPayoutEndpoints(app);
        MapFundHoldEndpoints(app);
        MapOpsEndpoints(app);

        app.MapGet("/ledger/trial-balance", TrialBalanceAsync).WithTags("Ledger").WithName("getTrialBalance").RequireStaff()
            .AddEndpointFilter(AdmitCallerTenant).Produces<TrialBalanceResponse>().ProducesProblem(StatusCodes.Status403Forbidden);
        return app;
    }

    private static string TenantOf(ClaimsPrincipal user) => user.Tenant() ?? TenantCatalog.DefaultTenant;

    /// <summary>
    /// Every Ledger route admits the caller's tenant against the catalog before it runs: a token whose tenant is unknown or disabled
    /// is refused with 403, so nothing is read or booked under a tenant the catalog does not run.
    /// </summary>
    private static async ValueTask<object?> AdmitCallerTenant(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var tenant = TenantOf(http.User);
        var admitted = http.RequestServices.GetRequiredService<TenantCatalog>().Admit(tenant);
        if (admitted.IsFailure)
        {
            return admitted.Error.ToProblem();
        }

        var write = !HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method);
        if (write && http.RequestServices.GetService<TenantPlacements>() is { } placements
            && await placements.ResolveAsync(tenant, http.RequestAborted) is { State: PlacementState.Migrating })
        {
            return Migrating();
        }

        var result = await next(context);
        if (write)
        {
            await StampCommitPositionAsync(http, result);
        }

        return result switch
        {
            ProblemHttpResult { ProblemDetails.Title: CellErrors.MigratingCode } => Migrating(),
            ProblemHttpResult { ProblemDetails.Title: CellErrors.SaturatedCode } =>
                LabRateLimiting.Retryable(StatusCodes.Status503ServiceUnavailable, CellErrors.SaturatedCode, CellErrors.CellSaturated.Message, 1),
            _ => result,
        };
    }

    private const int MigratingRetryAfterSeconds = 2;

    /// <summary>A tenant moving between cells answers 503 with Retry-After on every write: nothing was booked, so the same key is safe to retry.</summary>
    private static IResult Migrating() =>
        LabRateLimiting.Retryable(StatusCodes.Status503ServiceUnavailable, CellErrors.MigratingCode, CellErrors.TenantMigrating.Message, MigratingRetryAfterSeconds);

    private static bool Privileged(ClaimsPrincipal user) => user.IsService() || user.IsStaff();

    private static IResult? Guard(HttpContext http, IConfiguration configuration, string tenant, Guid customer)
    {
        var user = http.User;
        if (!user.TenantAllows(configuration, tenant))
        {
            return Error.NotFound("aggregate.not_found", "That resource was not found.").ToProblem();
        }

        if (http.RequestServices.GetRequiredService<TenantCatalog>().Admit(tenant) is { IsFailure: true } refused)
        {
            return refused.Error.ToProblem();
        }

        if (!configuration.IsEnabled())
        {
            return null;
        }

        return Privileged(user) || user.MayActFor(configuration, customer)
            ? null
            : Error.Forbidden("ledger.forbidden", "That belongs to another customer.").ToProblem();
    }

    private static async Task<IResult> FundAsync(
        FundWalletRequest body, HttpContext http, ICommandHandler<FundWalletCommand, Unit> handler, ILedgerQueries queries, IConfiguration configuration, CancellationToken ct)
    {
        if (!http.Request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        if (configuration.IsEnabled() && !Privileged(http.User))
        {
            return Error.Forbidden("ledger.forbidden", "Only the bank can credit a wallet.").ToProblem();
        }

        var tenant = TenantOf(http.User);
        var result = await handler.HandleAsync(new FundWalletCommand(tenant, body.CustomerId, body.Currency, body.AmountMinor, key), ct);
        return result.IsFailure
            ? result.Error.ToProblem()
            : Results.Created($"/wallets/{body.CustomerId}/{body.Currency}", await queries.WalletAsync(tenant, body.CustomerId, body.Currency, ct));
    }

    private static async Task<IResult> WalletAsync(Guid customerId, string currency, HttpContext http, ILedgerQueries queries, IConfiguration configuration, CancellationToken ct)
    {
        var tenant = TenantOf(http.User);
        return Guard(http, configuration, tenant, customerId)
            ?? await RoutedReadAsync(http, (store, token) => BookReads.WalletAsync(store, tenant, customerId, currency, token), () => queries.WalletAsync(tenant, customerId, currency, ct), ct);
    }

    private static async Task<IResult> StatementAsync(Guid customerId, string currency, HttpContext http, ILedgerQueries queries, IConfiguration configuration, CancellationToken ct)
    {
        var tenant = TenantOf(http.User);
        var account = AccountCode.Wallet(tenant, customerId, currency.ToUpperInvariant());
        return Guard(http, configuration, tenant, customerId)
            ?? await RoutedReadAsync(http, (store, token) => BookReads.StatementAsync(store, account, token), () => queries.StatementAsync(account, ct), ct);
    }

    private static async Task<IResult> OpenDepositAsync(
        OpenDepositRequest body, HttpContext http, ICommandHandler<OpenDepositCommand, Guid> handler, ILedgerQueries queries, IConfiguration configuration, CancellationToken ct)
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
            new OpenDepositCommand(tenant, body.CustomerId, body.Currency, body.PrincipalMinor, body.TermDays, body.RewardBasisPoints, body.Merchant, key), ct);
        return result.IsFailure
            ? result.Error.ToProblem()
            : Results.Created($"/deposits/{result.Value}", await queries.DepositAsync(result.Value, KeyedSteps.OpenDeposit, key, ct));
    }

    private static async Task<IResult> GetDepositAsync(Guid id, HttpContext http, ILedgerQueries queries, IConfiguration configuration, CancellationToken ct)
    {
        var view = await queries.DepositAsync(id, ct);
        return view is null ? NotFound("Deposit", id) : Guard(http, configuration, view.TenantId, view.CustomerId) ?? Results.Ok(view);
    }

    /// <summary>A step answers with the deposit as this key's own event left it, so a retry after a crash says what the first answer would have said.</summary>
    private static async Task<IResult> DepositStepAsync(
        Guid id, HttpContext http, ILedgerQueries queries, IConfiguration configuration, KeyedStep effect, Func<string, Task<Result<Unit>>> step, CancellationToken ct)
    {
        if (!http.Request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        var view = await queries.DepositAsync(id, ct);
        if (view is null)
        {
            return NotFound("Deposit", id);
        }

        if (Guard(http, configuration, view.TenantId, view.CustomerId) is { } refused)
        {
            return refused;
        }

        var result = await step(key);
        return result.IsFailure ? result.Error.ToProblem() : Results.Ok(await queries.DepositAsync(id, effect, key, ct));
    }

    private static async Task<IResult> AuthorizeCardAsync(
        AuthorizeCardRequest body, HttpContext http, ICommandHandler<AuthorizeCardCommand, Guid> handler, ILedgerQueries queries, IConfiguration configuration, CancellationToken ct)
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

        var result = await handler.HandleAsync(new AuthorizeCardCommand(tenant, body.CustomerId, body.Currency, body.AmountMinor, body.Merchant, key), ct);
        return result.IsFailure
            ? result.Error.ToProblem()
            : Results.Created($"/card-payments/{result.Value}", await queries.CardAsync(result.Value, KeyedSteps.AuthorizeCard, key, ct));
    }

    private static async Task<IResult> GetCardAsync(Guid id, HttpContext http, ILedgerQueries queries, IConfiguration configuration, CancellationToken ct)
    {
        var view = await queries.CardAsync(id, ct);
        return view is null ? NotFound("Card payment", id) : Guard(http, configuration, view.TenantId, view.CustomerId) ?? Results.Ok(view);
    }

    /// <summary>A step answers with the payment as this key's own event left it, so a capture retried after the payment settled still answers Captured.</summary>
    private static async Task<IResult> CardStepAsync(
        Guid id, HttpContext http, ILedgerQueries queries, IConfiguration configuration, bool staffOnly, KeyedStep effect, Func<string, Task<Result<Unit>>> step,
        CancellationToken ct)
    {
        if (!http.Request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        var view = await queries.CardAsync(id, ct);
        if (view is null)
        {
            return NotFound("Card payment", id);
        }

        if (Guard(http, configuration, view.TenantId, view.CustomerId) is { } refused)
        {
            return refused;
        }

        if (staffOnly && configuration.IsEnabled() && !Privileged(http.User))
        {
            return Error.Forbidden("ledger.forbidden", "Only the bank or the card network can do that.").ToProblem();
        }

        var result = await step(key);
        return result.IsFailure ? result.Error.ToProblem() : Results.Ok(await queries.CardAsync(id, effect, key, ct));
    }

    private static async Task<IResult> TrialBalanceAsync(HttpContext http, ILedgerQueries queries, CancellationToken ct) =>
        Results.Ok(await queries.TrialBalanceAsync(TenantOf(http.User), ct));

    private static IResult NotFound(string what, Guid id) => Error.NotFound("aggregate.not_found", $"{what} '{id}' was not found.").ToProblem();
}
