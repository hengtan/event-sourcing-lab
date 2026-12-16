using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Lab.Auth;
using Lab.EventSourcing;
using Lab.Postgres;
using Lab.SharedKernel;
using Lab.Sagas;
using Lab.Sagas.Postgres;
using Lab.Transfers.Application;
using Lab.Transfers.Contracts;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Lab.Transfers.Host;

public static class TransfersService
{
    public const string Name = "transfers";

    private const string CallerClient = "accounts-as-caller";

    private const string Schema = SagaSchema.Ddl + ReceiptStore.Ddl + TransferOpsStore.Ddl + """
        CREATE TABLE IF NOT EXISTS transfer_notifications (reference text PRIMARY KEY, transfer_id uuid NOT NULL, body text NOT NULL);
        """;

    public static WebApplication Build(string[] args, HostOverrides? overrides = null) => ServiceHost.Build(args, Register, MapEndpoints, overrides);

    private static void Register(IServiceCollection services, IConfiguration configuration)
    {
        var admin = configuration["Postgres:ConnectionString"] ?? "Host=localhost;Port=5432;Username=lab;Password=lab;Database=ledger";
        var database = configuration["Postgres:Database"] ?? Name;

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(_ => NpgsqlDataSource.Create(PostgresDatabase.WithDatabase(admin, database)));
        services.AddHostedService(sp => new SchemaInitializer(admin, database, sp.GetRequiredService<NpgsqlDataSource>()));
        services.AddSingleton<PostgresSagaStateStore>();
        services.AddSingleton<ISagaStateStore>(sp => sp.GetRequiredService<PostgresSagaStateStore>());
        services.AddSingleton<TransferOpsStore>();
        services.AddSingleton<ITransferNotifier, PostgresTransferNotifier>();
        services.AddSingleton(new ReceiptCodes(ReceiptCodes.KeyFrom(configuration)));
        services.AddSingleton<ReceiptStore>();
        services.AddHttpClient<IAccountsGateway, HttpAccountsGateway>(client =>
            client.BaseAddress = new Uri(configuration["Accounts:BaseUrl"] ?? "http://localhost:5080")).AddCorrelationPropagation().AddServiceToken(Name);
        services.AddHttpClient<IAccountDirectory, HttpAccountDirectory>(client =>
            client.BaseAddress = new Uri(configuration["Accounts:BaseUrl"] ?? "http://localhost:5080")).AddCorrelationPropagation().AddServiceToken(Name);
        services.AddHttpClient(CallerClient, client =>
            client.BaseAddress = new Uri(configuration["Accounts:BaseUrl"] ?? "http://localhost:5080")).AddCorrelationPropagation();
        services.AddSingleton(sp => new SagaOrchestrator<TransferContext>(
            TransferSaga.Define(sp.GetRequiredService<IAccountsGateway>(), sp.GetRequiredService<ITransferNotifier>()),
            sp.GetRequiredService<ISagaStateStore>(),
            SagaRetryPolicy.Exponential(configuration.GetValue("Transfers:RetryAttempts", 5), TimeSpan.FromMilliseconds(100)),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(TransferAdmissionSettings.From(configuration));
        services.AddSingleton<TransferAdmission>();
        var room = WaitingRoomSettings.From(configuration);
        services.AddSingleton(room);
        if (room.Enabled && RedisWaitingRoom.ConnectionFrom(configuration) is { } shared)
        {
            if (!QueueTokens.HasSharedKey(configuration))
            {
                throw new InvalidOperationException(
                    "A shared waiting room needs Transfers:WaitingRoom:SigningKey or Auth:SigningKey, so a token issued by one replica is valid on the others.");
            }

            var prefix = RedisWaitingRoom.PrefixFrom(configuration);
            services.AddSingleton<IWaitingRoom>(sp => new RedisWaitingRoom(
                RedisWaitingRoom.Connector(shared), prefix, room, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<RedisWaitingRoom>>()));
        }
        else
        {
            services.AddSingleton<IWaitingRoom>(sp => new WaitingRoom(room, sp.GetRequiredService<TimeProvider>()));
        }

        services.AddSingleton(new QueueTokens(QueueTokens.KeyFrom(configuration)));
        services.AddSingleton(sp =>
        {
            var quota = sp.GetService<TenantQuota>();
            var catalog = sp.GetRequiredService<Lab.Tenancy.TenantCatalog>();
            return new TransferGate(
                sp.GetRequiredService<TransferAdmission>(), sp.GetRequiredService<IWaitingRoom>(), sp.GetRequiredService<QueueTokens>(), room,
                tenant => quota?.RuleFor(tenant).Permit ?? catalog.Find(tenant)?.WriteQuota ?? TenantQuotaSettings.SafeDefaultWriteQuota,
                sp.GetRequiredService<TimeProvider>());
        });
        services.AddSingleton<WaitingRoomReleaser>();
        services.AddHostedService(sp => sp.GetRequiredService<WaitingRoomReleaser>());
        services.AddHostedService<SagaRunnerService>();
        services.AddSingleton<TransferAttentionMonitor>();
        services.AddHostedService(sp => sp.GetRequiredService<TransferAttentionMonitor>());
        services.AddFxQuotes(configuration);
    }

    private static void MapEndpoints(WebApplication app)
    {
        app.MapPost("/transfers", async (
            HttpRequest http, ClaimsPrincipal user, IConfiguration configuration, IHttpClientFactory clients, IAccountDirectory directory,
            StartTransferRequest body, SagaOrchestrator<TransferContext> orchestrator, TransferGate gate, ReceiptStore receipts, ISagaStateStore store,
            [FromHeader(Name = TransferGate.HeaderName)] string? queueToken, CancellationToken ct) =>
        {
            if (!http.Headers.TryGetValue("Idempotency-Key", out var header) || !Guid.TryParse(header, out var key))
            {
                return Results.Problem(
                    title: "Idempotency-Key must be a GUID",
                    detail: "The transfer id is derived from the key, your tenant and you, so a retried request returns the same transfer.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (body.Amount <= 0 || body.FromAccountId == body.ToAccountId)
            {
                return Error.Validation("transfer.invalid", "The amount must be positive and the accounts must differ.").ToProblem();
            }

            var tenant = user.Tenant() ?? "default";
            var owner = user.CustomerKey();
            var transferId = await ResolveIdAsync(key, tenant, owner, store, receipts, ct);
            if (await gate.CheckAsync(transferId, tenant, owner, queueToken, ct) is { } held)
            {
                return held;
            }

            string? currency = null;
            if (configuration.IsEnabled() && !user.IsService())
            {
                var (refused, seen) = await OwnershipProblemAsync(http, clients, body.FromAccountId, ct);
                if (refused is not null)
                {
                    return refused;
                }

                currency = seen;
            }

            if (currency is null && await store.LoadAsync(transferId, ct) is null)
            {
                using var scope = TenantContext.Begin(tenant);
                var found = await directory.CurrencyOfAsync(body.FromAccountId, ct);
                if (found.IsFailure)
                {
                    return found.Error.ToProblem();
                }

                currency = found.Value;
            }

            var code = await receipts.AssignAsync(transferId, tenant, owner, ct);
            var saga = await orchestrator.StartAsync(
                transferId, new TransferContext(transferId, body.FromAccountId, body.ToAccountId, body.Amount, tenant, owner, currency), ct);
            return Results.Accepted($"/transfers/{transferId}", ToResponse(saga, ReadContext(saga), code));
        })
            .RequiresIdempotencyKey().RequireCustomer()
            .Produces<TransferResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status410Gone)
            .WithName("startTransfer");

        app.MapGet("/transfers/waiting-room", async (
            [FromHeader(Name = TransferGate.HeaderName)] string queueToken, ClaimsPrincipal user, TransferGate gate, CancellationToken ct) =>
            await gate.StatusAsync(queueToken, user.Tenant() ?? "default", user.CustomerKey(), ct))
            .RequireCustomer()
            .Produces<WaitingRoomTicketResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status410Gone)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithName("getWaitingRoomTicket");

        app.MapGet("/transfers/{id:guid}", async (
            Guid id, ClaimsPrincipal user, IConfiguration configuration, ISagaStateStore store, ReceiptStore receipts, CancellationToken ct) =>
            await store.LoadAsync(id, ct) is { } saga && ReadContext(saga) is { } context
            && await receipts.FindByTransferAsync(id, ct) is var receipt && MaySee(user, configuration, context, receipt)
                ? Results.Ok(ToResponse(saga, context, OwnCode(receipt, user)))
                : Error.NotFound("transfer.not_found", $"Transfer '{id}' was not found.").ToProblem())
            .RequireCustomer()
            .Produces<TransferResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithName("getTransfer");

        app.MapGet("/receipts/{code}", async (string code, ClaimsPrincipal user, ISagaStateStore store, ReceiptStore receipts, CancellationToken ct) =>
            ReceiptCodes.IsWellFormed(code)
            && await receipts.FindByCodeAsync(user.Tenant() ?? "default", code, ct) is { } receipt
            && OwnCode(receipt, user) is not null
            && await store.LoadAsync(receipt.TransferId, ct) is { } saga
            && ReadContext(saga) is { } context
            && string.Equals(ReceiptCodes.NormalizeTenant(context.TenantId), receipt.Tenant, StringComparison.Ordinal)
            && (context.Owner is null || string.Equals(context.Owner, receipt.Owner, StringComparison.Ordinal))
                ? Results.Ok(new ReceiptResponse(
                    receipt.Code, saga.Id, saga.Status.ToString(), receipt.IssuedAt, context.Amount, context.FromAccountId, context.ToAccountId, saga.StartedAt))
                : Error.NotFound("receipt.not_found", "No receipt with this code was found.").ToProblem())
            .RequireCustomer()
            .Produces<ReceiptResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .WithName("getReceipt");

        app.MapGet("/transfers/{id:guid}/stream", StreamAsync)
            .RequireCustomer()
            .Produces<TransferStateEvent>(StatusCodes.Status200OK, ServerSentEvents.ContentType)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .WithName("streamTransfer");

        app.MapFxQuotes();
        app.MapTransferOps();
    }

    private static async Task<IResult> StreamAsync(
        Guid id, HttpContext http, ClaimsPrincipal user, IConfiguration configuration, ISagaStateStore store, ReceiptStore receipts, StreamLimiter limiter)
    {
        if (await store.LoadAsync(id, http.RequestAborted) is not { } first || ReadContext(first) is not { } context
            || !MaySee(user, configuration, context, await receipts.FindByTransferAsync(id, http.RequestAborted)))
        {
            return Error.NotFound("transfer.not_found", $"Transfer '{id}' was not found.").ToProblem();
        }

        using var lease = limiter.TryAcquire(user.CustomerKey());
        if (lease is null)
        {
            return ServerSentEvents.TooManyStreams();
        }

        var poll = TimeSpan.FromMilliseconds(Math.Max(10, configuration.GetValue("Streams:TransferPollMillis", 250)));
        await ServerSentEvents.PumpAsync(http, "transfer", TransferFramesAsync(id, first, http.Request.LastEventId(), store, poll, http.RequestAborted));
        return Results.Empty;
    }

    private static async IAsyncEnumerable<SseFrame> TransferFramesAsync(
        Guid id, SagaInstance first, long? after, ISagaStateStore store, TimeSpan poll, [EnumeratorCancellation] CancellationToken ct)
    {
        var saga = first;
        var last = after ?? -1L;
        var live = false;
        while (true)
        {
            if (saga.Version > last)
            {
                last = saga.Version;
                yield return TransferFrame(saga, saga.IsTerminal, live);
            }

            live = true;

            if (saga.IsTerminal)
            {
                yield break;
            }

            await Task.Delay(poll, ct);
            saga = await store.LoadAsync(id, ct) ?? saga;
        }
    }

    private static SseFrame TransferFrame(SagaInstance saga, bool final, bool live)
    {
        var timeline = saga.Timeline ?? [];
        var at = timeline.Count > 0 ? timeline[^1].At : saga.UpdatedAt;
        var step = saga.History.Count > 0 ? saga.History[^1] : null;
        return new SseFrame(
            saga.Version.ToString(CultureInfo.InvariantCulture), "transfer",
            JsonSerializer.Serialize(new TransferStateEvent(saga.Status.ToString(), step, at, saga.Version, saga.FailureReason), StreamJson), final,
            live ? at : null);
    }

    private static readonly JsonSerializerOptions StreamJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Asks Accounts, with the caller's own token, whether the source account is the caller's. A yes carries the account, so its currency comes
    /// back too and no second call is needed to count the transfer's money in minor units.
    /// </summary>
    private static async Task<(IResult? Problem, string? Currency)> OwnershipProblemAsync(
        HttpRequest http, IHttpClientFactory clients, Guid fromAccountId, CancellationToken ct)
    {
        using var probe = new HttpRequestMessage(HttpMethod.Get, $"/accounts/{fromAccountId}/ledger");
        probe.Headers.Authorization = AuthenticationHeaderValue.Parse(http.Headers.Authorization.ToString());
        using var response = await clients.CreateClient(CallerClient).SendAsync(probe, ct);
        if (response.IsSuccessStatusCode)
        {
            return (null, await HttpAccountDirectory.ReadCurrencyAsync(response, ct));
        }

        return (response.StatusCode switch
        {
            HttpStatusCode.Forbidden => Error.Forbidden("transfer.forbidden", "The source account belongs to another customer.").ToProblem(),
            HttpStatusCode.NotFound => Error.NotFound("account.not_found", $"Account '{fromAccountId}' was not found.").ToProblem(),
            HttpStatusCode.TooManyRequests => LabRateLimiting.Retryable(
                StatusCodes.Status429TooManyRequests, LabRateLimiting.RateLimitedCode, "Too many requests. Try again after the time in the Retry-After header.",
                response.Headers.RetryAfter?.Delta is { } wait ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)) : 1),
            _ => LabRateLimiting.Retryable(StatusCodes.Status503ServiceUnavailable, "accounts.unavailable", "The source account could not be checked.", 1),
        }, null);
    }

    /// <summary>
    /// The transfer id for an Idempotency-Key: derived from the tenant, the caller and the key, so the same key sent by two tenants or two customers
    /// names two transfers. A transfer stored under the bare key before ids were derived still answers a retry, but only from the caller its receipt
    /// names. See docs/MULTITENANCY.md.
    /// </summary>
    public static Guid IdFor(string tenant, string owner, Guid key) =>
        DerivedId.For("transfer", $"{Uri.EscapeDataString(ReceiptCodes.NormalizeTenant(tenant))}/{Uri.EscapeDataString(owner)}", key.ToString("D"));

    private static async Task<Guid> ResolveIdAsync(Guid key, string tenant, string owner, ISagaStateStore store, ReceiptStore receipts, CancellationToken ct)
    {
        var id = IdFor(tenant, owner, key);
        if (await store.LoadAsync(id, ct) is not null)
        {
            return id;
        }

        return await store.LoadAsync(key, ct) is { } legacy && ReadContext(legacy) is { Owner: null } context
            && string.Equals(ReceiptCodes.NormalizeTenant(context.TenantId), ReceiptCodes.NormalizeTenant(tenant), StringComparison.Ordinal)
            && await receipts.FindByTransferAsync(key, ct) is { } receipt
            && receipt.Tenant == ReceiptCodes.NormalizeTenant(tenant) && string.Equals(receipt.Owner, owner, StringComparison.Ordinal)
                ? key
                : id;
    }

    /// <summary>
    /// The caller that started the transfer, a service of its tenant and a platform service may read it; auth-off runs see everything. A transfer
    /// with no owner recorded falls back to the owner on its receipt, and one with neither is shown only to services.
    /// </summary>
    private static bool MaySee(ClaimsPrincipal user, IConfiguration configuration, TransferContext context, StoredReceipt? receipt) =>
        user.TenantAllows(configuration, context.TenantId)
        && (!configuration.IsEnabled() || user.IsService() || (context.Owner ?? LegacyOwner(context, receipt)) is { } owner && string.Equals(owner, user.CustomerKey(), StringComparison.Ordinal));

    private static string? LegacyOwner(TransferContext context, StoredReceipt? receipt) =>
        receipt is not null && receipt.Tenant == ReceiptCodes.NormalizeTenant(context.TenantId) ? receipt.Owner : null;

    private static TransferContext? ReadContext(SagaInstance saga)
    {
        try
        {
            return JsonSerializer.Deserialize<TransferContext>(saga.ContextJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? OwnCode(StoredReceipt? receipt, ClaimsPrincipal user) =>
        receipt is not null && receipt.Tenant == ReceiptCodes.NormalizeTenant(user.Tenant()) && receipt.Owner == user.CustomerKey() ? receipt.Code : null;

    private static TransferResponse ToResponse(SagaInstance saga, TransferContext? context, string? receiptCode = null)
    {
        var timeline = saga.Timeline ?? [];
        var steps = saga.History.Select((entry, i) => new TransferStepResponse(entry, i < timeline.Count && timeline[i].Entry == entry ? timeline[i].At : null));
        return new TransferResponse(
            saga.Id, saga.Status.ToString(), saga.FailureReason, saga.History, context?.FromAccountId, context?.ToAccountId, context?.Amount,
            saga.StartedAt, saga.UpdatedAt, [.. steps], saga.CorrelationId, receiptCode);
    }

    private sealed class SchemaInitializer(string admin, string database, NpgsqlDataSource dataSource) : IHostedService
    {
        public async Task StartAsync(CancellationToken ct)
        {
            await PostgresDatabase.EnsureExistsAsync(admin, database, ct);
            await using var command = dataSource.CreateCommand(Schema);
            await command.ExecuteNonQueryAsync(ct);
        }

        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }
}

internal sealed class PostgresTransferNotifier(NpgsqlDataSource dataSource) : ITransferNotifier
{
    public async Task<Result> NotifyAsync(TransferContext transfer, string reference, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "INSERT INTO transfer_notifications (reference, transfer_id, body) VALUES (@reference, @transfer, @body) ON CONFLICT (reference) DO NOTHING");
        command.Parameters.AddWithValue("reference", reference);
        command.Parameters.AddWithValue("transfer", transfer.TransferId);
        command.Parameters.AddWithValue("body", $"Transfer of {transfer.Amount:0.00} completed.");
        await command.ExecuteNonQueryAsync(ct);
        return Result.Success();
    }
}

/// <summary>
/// Drives every open saga, including the ones a previous process left half done. There is no separate recovery path:
/// starting up and resuming are the same loop. Sagas run in parallel, up to Transfers:RunnerConcurrency, but one saga is never driven twice at once
/// by this process, so its steps stay in order. Two runners cannot corrupt a saga either, because each save checks the version.
/// </summary>
internal sealed class SagaRunnerService(
    SagaOrchestrator<TransferContext> orchestrator, ISagaStateStore store, IConfiguration configuration, ILogger<SagaRunnerService> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, Task> _driving = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var concurrency = Math.Max(1, configuration.GetValue("Transfers:RunnerConcurrency", 32));
        var idle = TimeSpan.FromMilliseconds(Math.Max(10, configuration.GetValue("Transfers:RunnerIdleMillis", 100)));
        using var slots = new SemaphoreSlim(concurrency, concurrency);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var started = 0;
                try
                {
                    foreach (var id in await store.ListOpenAsync(concurrency * 4, stoppingToken))
                    {
                        if (_driving.ContainsKey(id))
                        {
                            continue;
                        }

                        await slots.WaitAsync(stoppingToken);
                        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _driving[id] = finished.Task;
                        _ = DriveAsync(id, slots, finished, stoppingToken);
                        started++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "The saga runner failed; it will try again.");
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                    continue;
                }

                await Task.Delay(started > 0 ? TimeSpan.FromMilliseconds(5) : idle, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            await Task.WhenAll(_driving.Values);
        }
    }

    private async Task DriveAsync(Guid id, SemaphoreSlim slots, TaskCompletionSource finished, CancellationToken ct)
    {
        try
        {
            await Task.Yield();
            await orchestrator.ResumeAsync(id, ct);
        }
        catch (SagaConcurrencyException)
        {
            logger.LogWarning("Saga {SagaId} is being driven by another runner; skipping.", id);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Driving saga {SagaId} failed; it will be picked up again.", id);
            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
        }
        finally
        {
            _driving.TryRemove(id, out _);
            slots.Release();
            finished.SetResult();
        }
    }
}
