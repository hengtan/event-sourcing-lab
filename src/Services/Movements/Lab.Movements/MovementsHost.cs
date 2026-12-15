using System.Net;
using System.Security.Cryptography;
using System.Text;
using Lab.Movements.Domain;
using Lab.Movements.LegacyAcl;

namespace Lab.Movements;

/// <summary>
/// The Movements service that takes the statement, transfer history and transfer routes over from the monolith. It imports a
/// tenant's history through the anti-corruption layer and, while Legacy:WriteBack is on, accepts a transfer only after the monolith
/// recorded it, so a rollback to the monolith never loses a write. The why is in docs/STRANGLER-FIG.md.
/// </summary>
public static class MovementsHost
{
    public const string ServedByHeader = "X-Served-By";
    public const string ServedBy = "movements";
    public const string TenantHeader = "X-Tenant-Id";
    public const string MigrationKeyHeader = "X-Migration-Key";

    public static WebApplication Build(string[] args, IReadOnlyDictionary<string, string?>? overrides = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        if (overrides is not null)
        {
            builder.Configuration.AddInMemoryCollection(overrides);
        }

        var legacyAddress = builder.Configuration["Legacy:BaseAddress"] ?? "http://localhost:5098";
        var legacyKey = builder.Configuration["Legacy:ApiKey"] ?? "dev-legacy-key";
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<MovementsStore>();
        builder.Services.AddHttpClient<LegacyClient>(http =>
        {
            http.BaseAddress = new Uri(legacyAddress);
            http.Timeout = TimeSpan.FromMilliseconds(builder.Configuration.GetValue("Legacy:TimeoutMs", 3000));
            http.DefaultRequestHeaders.Add(LegacyClient.ApiKeyHeader, legacyKey);
        });

        var app = builder.Build();
        var writeBack = app.Configuration.GetValue("Legacy:WriteBack", true);
        var migrationKey = app.Configuration["Migration:ApiKey"] ?? "dev-migration-key";
        var store = app.Services.GetRequiredService<MovementsStore>();
        var clock = app.Services.GetRequiredService<TimeProvider>();

        app.Use((context, next) =>
        {
            context.Response.Headers[ServedByHeader] = ServedBy;
            return next(context);
        });

        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
        app.MapGet("/health/ready", () => Results.Ok(new { status = "ready" }));

        app.MapGet("/accounts/{accountId}/statement", (string accountId, HttpRequest request) =>
            Tenant(request) is not { } tenant ? TenantRequired()
            : store.HasAccount(tenant, PublicContract.CanonicalAccountId(accountId))
                ? Results.Ok(PublicContract.Statement(accountId, store.Movements(tenant, PublicContract.CanonicalAccountId(accountId))))
            : Code("account_not_found", HttpStatusCode.NotFound));

        app.MapGet("/accounts/{accountId}/transfers", (string accountId, HttpRequest request) =>
            Tenant(request) is not { } tenant ? TenantRequired()
            : store.HasAccount(tenant, PublicContract.CanonicalAccountId(accountId))
                ? Results.Ok(PublicContract.Transfers(accountId, store.Transfers(tenant, PublicContract.CanonicalAccountId(accountId))))
            : Code("account_not_found", HttpStatusCode.NotFound));

        app.MapPost("/transfers", async (TransferRequest body, HttpRequest request, LegacyClient legacy, CancellationToken ct) =>
        {
            if (Tenant(request) is not { } tenant)
            {
                return TenantRequired();
            }

            var key = request.Headers["Idempotency-Key"].ToString();
            if (key.Length is 0 or > 128)
            {
                return Code("idempotency_key_required", HttpStatusCode.BadRequest);
            }

            if (string.IsNullOrWhiteSpace(body.From) || string.IsNullOrWhiteSpace(body.To)
                || !PublicContract.TryParseMoney(body.Amount, out var amount) || amount <= 0)
            {
                return Code("invalid_request", HttpStatusCode.BadRequest);
            }

            var from = PublicContract.CanonicalAccountId(body.From);
            var to = PublicContract.CanonicalAccountId(body.To);
            if (from == to)
            {
                return Code("invalid_request", HttpStatusCode.BadRequest);
            }

            var description = string.IsNullOrWhiteSpace(body.Description) ? "TRANSFERENCIA" : body.Description.Trim();
            if (store.ByKey(tenant, key) is { } seen)
            {
                return seen.From == from && seen.To == to && seen.AmountMinor == amount
                    ? Results.Json(PublicContract.Transfer(seen), statusCode: StatusCodes.Status201Created)
                    : Code("idempotency_key_reused", HttpStatusCode.Conflict);
            }

            if (writeBack)
            {
                return await WriteThroughLegacyAsync(legacy, store, tenant, from, to, amount, description, key, ct);
            }

            var result = store.Transfer(tenant, from, to, amount, description, key, clock.GetUtcNow());
            return result.Outcome switch
            {
                TransferOutcome.Created or TransferOutcome.Replayed => Results.Json(PublicContract.Transfer(result.Transfer!), statusCode: StatusCodes.Status201Created),
                TransferOutcome.AccountMissing => Code("account_not_found", HttpStatusCode.NotFound),
                TransferOutcome.InsufficientFunds => Code("insufficient_funds", HttpStatusCode.UnprocessableEntity),
                _ => Code("idempotency_key_reused", HttpStatusCode.Conflict),
            };
        });

        app.MapPost("/migration/tenants/{tenant}/import", async (string tenant, HttpRequest request, LegacyClient legacy, CancellationToken ct) =>
        {
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(request.Headers[MigrationKeyHeader].ToString()), Encoding.UTF8.GetBytes(migrationKey)))
            {
                return Code("migration_forbidden", HttpStatusCode.Unauthorized);
            }

            var export = await legacy.ExportAsync(tenant, ct);
            if (export.Contas.Concat<object>(export.Movimentos).Concat(export.Transferencias).Any(r => !BelongsTo(r, tenant)))
            {
                return Code("import_tenant_mismatch", HttpStatusCode.UnprocessableEntity);
            }

            try
            {
                var accounts = export.Contas.Select(LegacyTranslator.ToAccount).ToList();
                var movements = export.Movimentos.Select(LegacyTranslator.ToMovement).ToList();
                var transfers = export.Transferencias.Select(LegacyTranslator.ToTransfer).ToList();
                store.Upsert(accounts, movements, transfers);
                return Results.Ok(new { tenant, accounts = accounts.Count, movements = movements.Count, transfers = transfers.Count });
            }
            catch (LegacyTranslationException e)
            {
                return Results.Json(new { code = "import_rejected", detail = e.Message }, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        });

        return app;
    }

    private static async Task<IResult> WriteThroughLegacyAsync(
        LegacyClient legacy, MovementsStore store, string tenant, string from, string to, long amount, string description, string key, CancellationToken ct)
    {
        LegacyWriteOutcome outcome;
        try
        {
            outcome = await legacy.TransferAsync(LegacyTranslator.ToLegacyRequest(tenant, from, to, amount, description, key), ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return Code("legacy_unavailable", HttpStatusCode.ServiceUnavailable);
        }
        catch (LegacyTranslationException)
        {
            return Code("account_not_found", HttpStatusCode.NotFound);
        }

        switch (outcome.Status)
        {
            case HttpStatusCode.Created or HttpStatusCode.OK when outcome.Retorno is { } retorno:
                var transfer = LegacyTranslator.ToTransfer(retorno.Transferencia);
                store.Upsert([], retorno.Movimentos.Select(LegacyTranslator.ToMovement), [transfer]);
                return Results.Json(PublicContract.Transfer(transfer), statusCode: StatusCodes.Status201Created);
            case HttpStatusCode.NotFound:
                return Code("account_not_found", HttpStatusCode.NotFound);
            case HttpStatusCode.UnprocessableEntity:
                return Code("insufficient_funds", HttpStatusCode.UnprocessableEntity);
            case HttpStatusCode.Conflict:
                return Code("idempotency_key_reused", HttpStatusCode.Conflict);
            case HttpStatusCode.BadRequest:
                return Code("invalid_request", HttpStatusCode.BadRequest);
            default:
                return Code("legacy_unavailable", HttpStatusCode.ServiceUnavailable);
        }
    }

    private static bool BelongsTo(object row, string tenant) => row switch
    {
        LegacyConta c => c.CdEmpresa == tenant,
        LegacyMovimento m => m.CdEmpresa == tenant,
        LegacyTransferencia t => t.CdEmpresa == tenant,
        _ => false,
    };

    private static string? Tenant(HttpRequest request) =>
        request.Headers[TenantHeader].ToString() is { Length: > 0 and <= 64 } tenant ? tenant : null;

    private static IResult TenantRequired() => Code("tenant_required", HttpStatusCode.BadRequest);

    private static IResult Code(string code, HttpStatusCode status) => Results.Json(new { code }, statusCode: (int)status);
}
