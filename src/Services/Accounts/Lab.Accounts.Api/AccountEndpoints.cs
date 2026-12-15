using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Application;
using Lab.Auth;
using Lab.Projections;
using Lab.SharedKernel;
using Lab.Tenancy;
using Lab.Web;
using System.Security.Claims;

namespace Lab.Accounts.Api;

public static class AccountEndpoints
{
    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        var accounts = app.MapGroup("/accounts").WithTags("Accounts").RequireCustomer().AddEndpointFilter<AccountOwnerFilter>();

        accounts.MapPost("/", OpenAsync).WithName("openAccount").RequiresIdempotencyKey()
            .Produces<AccountResponse>(StatusCodes.Status201Created).ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);
        accounts.MapPost("/{id:guid}/deposits", DepositAsync).WithName("deposit").RequiresIdempotencyKey().SettlesUnknownOutcomeOnRepeat()
            .Produces<AccountResponse>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        accounts.MapPost("/{id:guid}/withdrawals", WithdrawAsync).WithName("withdraw").RequiresIdempotencyKey().SettlesUnknownOutcomeOnRepeat()
            .Produces<AccountResponse>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        accounts.MapPost("/{id:guid}/card-purchases", CardPurchaseAsync).WithName("authorizeCardPurchase").RequiresIdempotencyKey().SettlesUnknownOutcomeOnRepeat()
            .Produces<AccountResponse>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        accounts.MapPost("/{id:guid}/transfers-out", TransferOutAsync).WithName("transferOut")
            .Produces<AccountResponse>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        accounts.MapGet("/", ListAsync).WithName("listAccounts").Produces<AccountListResponse>();
        accounts.MapGet("/{id:guid}", GetAsync).WithName("getAccount").Produces<AccountResponse>().ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound).AcceptsMinRevision();
        accounts.MapGet("/{id:guid}/ledger", GetLedgerAsync).WithName("getLedger").Produces<AccountResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        accounts.MapGet("/{id:guid}/statement", GetStatementAsync).WithName("getStatement").Produces<StatementResponse>().ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound).AcceptsMinRevision();
        accounts.MapGet("/{id:guid}/spending/{month}", GetSpendingAsync).WithName("getSpending").Produces<SpendingResponse>().ProducesProblem(StatusCodes.Status400BadRequest);
        accounts.MapGet("/{id:guid}/balance-at", GetBalanceAtAsync).WithName("getBalanceAt").Produces<BalanceAtResponse>().ProducesProblem(StatusCodes.Status404NotFound);

        accounts.MapGet("/{id:guid}/stream", StreamAsync).WithName("streamAccount")
            .Produces<AccountChangedEvent>(StatusCodes.Status200OK, ServerSentEvents.ContentType)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status429TooManyRequests);

        accounts.MapGet("/{id:guid}/journal", GetJournalAsync).WithName("getJournal").Produces<JournalResponse>().ProducesProblem(StatusCodes.Status404NotFound);

        app.MapGet("/admin/reconciliation", ReconcileAsync).WithTags("Admin").WithName("reconcile").RequiresAdminKey()
            .Produces<ReconciliationResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        app.MapPost("/admin/projections/{name}/rebuild", RebuildAsync).WithTags("Admin").WithName("rebuildProjection").RequiresAdminKey()
            .Produces(StatusCodes.Status202Accepted).ProducesProblem(StatusCodes.Status404NotFound);
        return app;
    }

    private static IResult NotFound(Guid id) =>
        Error.NotFound("aggregate.not_found", $"Account '{id}' was not found.").ToProblem();

    private static AccountResponse ToResponse(AccountView v) => new(v.AccountId, v.HolderId, v.Currency, v.Balance, v.Version, v.TenantId);

    private static async Task<IResult> OpenAsync(
        OpenAccountRequest body, HttpRequest request, ClaimsPrincipal user, IConfiguration configuration,
        ICommandHandler<OpenAccountCommand, Guid> handler, IAccountLedger ledger, TenantCatalog catalog, CancellationToken ct)
    {
        if (!request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        if (!user.MayActFor(configuration, body.HolderId))
        {
            return Error.Forbidden("account.forbidden", "An account can only be opened for the signed in customer.").ToProblem();
        }

        var tenantId = user.Tenant() ?? TenantCatalog.DefaultTenant;
        if (configuration.IsEnabled() && !user.IsPlatformService())
        {
            var admitted = catalog.Admit(user.Tenant());
            if (admitted.IsFailure)
            {
                return admitted.Error.ToProblem();
            }

            var tenant = admitted.Value;
            if (!string.Equals(tenant.Currency, body.Currency, StringComparison.OrdinalIgnoreCase))
            {
                return Error.BusinessRule("account.currency_not_allowed", $"{tenant.Name} opens accounts in {tenant.Currency}.").ToProblem();
            }
        }

        var result = await handler.HandleAsync(new OpenAccountCommand(body.HolderId, body.Currency, key, tenantId), ct);
        if (result.IsFailure)
        {
            return result.Error.ToProblem();
        }

        var view = await ledger.GetAsync(result.Value, ct);
        return Results.Created($"/accounts/{result.Value}", view is null ? null : ToResponse(view));
    }

    private static async Task<IResult> DepositAsync(
        Guid id, MoneyRequest body, HttpRequest request, ClaimsPrincipal user, IConfiguration configuration,
        ICommandHandler<DepositCommand, Unit> handler, IAccountLedger ledger, CancellationToken ct)
    {
        if (!request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        if (body.CounterpartyAccountId is not null && configuration.IsEnabled() && !user.IsService())
        {
            return Error.Forbidden("deposit.counterparty_forbidden", "Only platform services may state the counterparty of a deposit.").ToProblem();
        }

        return await RespondAsync(
            await handler.HandleAsync(new DepositCommand(id, body.Amount, key, body.Reference, body.CounterpartyAccountId), ct), id, ledger, ct);
    }

    private static async Task<IResult> CardPurchaseAsync(
        Guid id, CardPurchaseRequest body, HttpRequest request, ICommandHandler<AuthorizeCardPurchaseCommand, Unit> handler,
        IAccountLedger ledger, CancellationToken ct)
    {
        if (!request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        return await RespondAsync(
            await handler.HandleAsync(new AuthorizeCardPurchaseCommand(id, body.Amount, body.Merchant, key, body.Reference), ct), id, ledger, ct);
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

    /// <summary>
    /// Writes answer from the event store, so the caller always sees its own write. When the store stops answering that read, the write
    /// has already been applied and its idempotency record kept, so the caller hears store.outcome_unknown and the repeat with the same key
    /// replays the result; store.unavailable would tell it the request stopped before it finished, which is false here.
    /// </summary>
    private static async Task<IResult> RespondAsync(Result<Unit> result, Guid id, IAccountLedger ledger, CancellationToken ct)
    {
        if (result.IsFailure)
        {
            return result.Error.ToProblem();
        }

        try
        {
            var view = await ledger.GetAsync(id, ct);
            return view is null ? NotFound(id) : Results.Ok(ToResponse(view));
        }
        catch (StoreUnavailableException e)
        {
            throw new StoreOutcomeUnknownException(
                $"Account '{id}' was written, but reading it back for the response did not finish: the event store stopped answering.", e);
        }
    }

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, IConfiguration configuration, IAccountQueries queries, CancellationToken ct)
    {
        if (!Guid.TryParse(user.FindFirst(LabClaims.Subject)?.Value, out var holder))
        {
            return Results.Ok(new AccountListResponse([]));
        }

        var owned = await queries.ListForHolderAsync(holder, ct);
        var visible = owned.Where(a => user.TenantAllows(configuration, a.TenantId)).Select(a => new AccountSummary(a.AccountId, a.Currency, a.TenantId));
        return Results.Ok(new AccountListResponse([.. visible]));
    }

    private static async Task<IResult> GetAsync(
        Guid id, HttpRequest request, HttpResponse response, IAccountQueries queries, IAccountLedger ledger, FreshReads fresh, CancellationToken ct)
    {
        var min = request.MinRevision();
        if (min.IsFailure)
        {
            return min.Error.ToProblem();
        }

        if (min.Value is { } revision)
        {
            var read = await ReadAtLeastAsync(id, revision, response, ledger, fresh, ct);
            return read.Model is { } model ? Results.Ok(ToResponse(AccountReadModelViews.Of(model))) : read.Problem!;
        }

        var view = await queries.GetAsync(id, ct);
        return view is null ? NotFound(id) : Results.Ok(ToResponse(view));
    }

    /// <summary>
    /// Waits, bounded, for the projection to reach the revision the caller wrote. A revision the stream never reached is the
    /// caller's mistake (400) and is answered at once, without waiting. Running out of time is a 409 with Retry-After, because
    /// the read is fine and only early: it is not the TLS early data 425 is defined for, and not an outage worth a 503.
    /// </summary>
    private static async Task<(AccountReadModel? Model, IResult? Problem)> ReadAtLeastAsync(
        Guid id, long revision, HttpResponse response, IAccountLedger ledger, FreshReads fresh, CancellationToken ct)
    {
        var truth = await ledger.GetAsync(id, ct);
        if (truth is null)
        {
            return (null, NotFound(id));
        }

        if (truth.Version < revision)
        {
            return (null, Error.Validation("read.revision_not_written", $"Account '{id}' is at version {truth.Version}; version {revision} was never written.").ToProblem());
        }

        var read = await fresh.WaitForAsync(id, revision, ct);
        if (read.CaughtUp)
        {
            return (read.Model, null);
        }

        var seconds = (int)Math.Ceiling(fresh.Options.RetryAfter.TotalSeconds);
        response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        return (null, Results.Problem(
            title: "projection.behind",
            detail: $"The read model of account '{id}' has not reached version {revision} yet. Retry after {seconds}s or read /ledger.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: new Dictionary<string, object?> { ["minRevision"] = revision, ["currentRevision"] = read.Model?.Version }));
    }

    private static async Task<IResult> StreamAsync(
        Guid id, HttpContext http, ClaimsPrincipal user, IAccountLedger ledger, IAccountQueries queries,
        IAccountChangeNotifier notifier, StreamLimiter limiter)
    {
        if (await ledger.GetAsync(id, http.RequestAborted) is null)
        {
            return NotFound(id);
        }

        using var lease = limiter.TryAcquire(user.CustomerKey());
        if (lease is null)
        {
            return ServerSentEvents.TooManyStreams();
        }

        using var subscription = notifier.Subscribe(id);
        var after = http.Request.LastEventId();
        var current = await queries.GetStatementAsync(id, http.RequestAborted);
        var initial = current is null || (after is { } seen && current.Version <= seen)
            ? null
            : AccountChange.Of(current, current.Statement.Length > 0 ? current.Statement[^1].At : DateTimeOffset.UnixEpoch);

        await ServerSentEvents.PumpAsync(http, "account", AccountFramesAsync(initial, after, subscription, http.RequestAborted));
        return Results.Empty;
    }

    private static async IAsyncEnumerable<SseFrame> AccountFramesAsync(
        AccountChange? initial, long? after, IAccountSubscription subscription, [EnumeratorCancellation] CancellationToken ct)
    {
        var last = after ?? -1L;
        if (initial is not null)
        {
            last = initial.Revision;
            yield return AccountFrame(initial, live: false);
        }

        await foreach (var change in subscription.ReadAllAsync(ct))
        {
            if (change.Revision > last)
            {
                last = change.Revision;
                yield return AccountFrame(change, live: true);
            }
        }
    }

    private static SseFrame AccountFrame(AccountChange change, bool live) =>
        new(change.Revision.ToString(CultureInfo.InvariantCulture), "balance",
            JsonSerializer.Serialize(new AccountChangedEvent(change.Balance, change.Currency, change.Revision, change.OccurredAt), StreamJson),
            OccurredAt: live ? change.OccurredAt : null);

    private static readonly JsonSerializerOptions StreamJson = new(JsonSerializerDefaults.Web);

    private static async Task<IResult> GetLedgerAsync(Guid id, IAccountLedger ledger, CancellationToken ct)
    {
        var view = await ledger.GetAsync(id, ct);
        return view is null ? NotFound(id) : Results.Ok(ToResponse(view));
    }

    private static async Task<IResult> GetStatementAsync(
        Guid id, HttpRequest request, HttpResponse response, IAccountQueries queries, IAccountLedger ledger, FreshReads fresh, CancellationToken ct)
    {
        var min = request.MinRevision();
        if (min.IsFailure)
        {
            return min.Error.ToProblem();
        }

        AccountReadModel? model;
        if (min.Value is { } revision)
        {
            var read = await ReadAtLeastAsync(id, revision, response, ledger, fresh, ct);
            if (read.Problem is not null)
            {
                return read.Problem;
            }

            model = read.Model;
        }
        else
        {
            model = await queries.GetStatementAsync(id, ct);
        }

        return model is null
            ? NotFound(id)
            : Results.Ok(new StatementResponse(
                id, model.Balance, [.. model.Statement.Select((l, i) => new StatementLineResponse(
                    l.Revision is { } r ? JournalProjector.IdOf(id, r) : $"{id}:legacy-{i:D6}", l.Kind, l.EventType ?? LegacyEventType(l.Kind),
                    l.Amount, l.At, l.Reference, l.Merchant, l.CounterpartyAccountId, l.CorrelationId, l.Revision))]));
    }

    private static string LegacyEventType(string kind) => kind switch
    {
        "account-opened" => nameof(Domain.AccountOpened),
        "deposit" => nameof(Domain.MoneyDeposited),
        "withdrawal" => nameof(Domain.MoneyWithdrawn),
        "transfer-out" => nameof(Domain.MoneyTransferred),
        "card-purchase" => nameof(Domain.CardPurchaseAuthorized),
        _ => kind,
    };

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

    private static async Task<IResult> GetJournalAsync(Guid id, IAccountQueries queries, IJournalQueries journal, CancellationToken ct)
    {
        if (await queries.GetAsync(id, ct) is null)
        {
            return NotFound(id);
        }

        var entries = await journal.ForAccountAsync(id, ct);
        return Results.Ok(new JournalResponse(id, [.. entries.Select(e => new JournalEntryResponse(
            e.Id, e.Revision, e.Kind, e.EventType ?? LegacyEventType(e.Kind), e.At, e.Reference,
            [.. e.Postings.Select(p => new PostingResponse(p.Ledger, Chart.Names[p.Ledger], p.AccountId, p.Debit, p.Credit))],
            e.CounterpartyAccountId, e.CorrelationId))]));
    }

    private static async Task<IResult> ReconcileAsync(HttpRequest request, IConfiguration configuration, IJournalQueries journal, CancellationToken ct)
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

        var r = await journal.ReconcileAsync(ct);
        LabMetrics.Reconciliation(r.Healthy, r.Divergences.Count);
        return Results.Ok(new ReconciliationResponse(
            r.At, r.Healthy, r.Balanced, r.Entries, r.Accounts, r.Lagging, r.Debits, r.Credits, r.InTransit,
            [.. r.Trial.Select(t => new TrialLineResponse(t.Ledger, t.Name, t.Debit, t.Credit))],
            [.. r.Divergences.Select(d => new DivergenceResponse(d.AccountId, d.Reason, d.Journal, d.ReadModel))]));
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

        try
        {
            await rebuilder.RebuildAsync(name, ct);
        }
        catch (NotLeaderException e)
        {
            return Error.Conflict("projection.not_leader", e.Message).ToProblem();
        }

        return Results.Accepted();
    }
}
