using System.Security.Cryptography;
using System.Text;

namespace Lab.LegacyMonolith;

/// <summary>
/// The legacy monolith the Strangler Fig migration retires: it serves the published statement, transfer history and transfer routes
/// from one shared store, plus the two native routes the new service's anti-corruption layer reads and writes through. The why is in
/// docs/STRANGLER-FIG.md.
/// </summary>
public static class LegacyHost
{
    public const string ServedByHeader = "X-Served-By";
    public const string ServedBy = "legacy-monolith";
    public const string ApiKeyHeader = "X-Legacy-Key";

    public static WebApplication Build(string[] args, IReadOnlyDictionary<string, string?>? overrides = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        if (overrides is not null)
        {
            builder.Configuration.AddInMemoryCollection(overrides);
        }

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<LegacyDatabase>();

        var app = builder.Build();
        var apiKey = app.Configuration["Legacy:ApiKey"] ?? "dev-legacy-key";
        var db = app.Services.GetRequiredService<LegacyDatabase>();
        if (app.Configuration.GetValue("Legacy:SeedDemo", false))
        {
            SeedDemo(db);
        }

        app.Use((context, next) =>
        {
            context.Response.Headers[ServedByHeader] = ServedBy;
            return next(context);
        });

        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
        app.MapGet("/health/ready", () => Results.Ok(new { status = "ready" }));

        app.MapGet("/accounts/{accountId}/statement", (string accountId, HttpRequest request) =>
        {
            if (Tenant(request) is not { } tenant)
            {
                return TenantRequired();
            }

            var nr = LegacyFormats.AccountNumber(accountId);
            return db.HasAccount(tenant, nr)
                ? Results.Ok(LegacyPublicApi.Statement(accountId, db.Movements(tenant, nr)))
                : Results.Json(new { code = "account_not_found" }, statusCode: StatusCodes.Status404NotFound);
        });

        app.MapGet("/accounts/{accountId}/transfers", (string accountId, HttpRequest request) =>
        {
            if (Tenant(request) is not { } tenant)
            {
                return TenantRequired();
            }

            var nr = LegacyFormats.AccountNumber(accountId);
            return db.HasAccount(tenant, nr)
                ? Results.Ok(LegacyPublicApi.Transfers(accountId, db.Transfers(tenant, nr)))
                : Results.Json(new { code = "account_not_found" }, statusCode: StatusCodes.Status404NotFound);
        });

        app.MapPost("/transfers", (TransferRequest body, HttpRequest request) =>
        {
            if (Tenant(request) is not { } tenant)
            {
                return TenantRequired();
            }

            var key = request.Headers["Idempotency-Key"].ToString();
            if (key.Length is 0 or > 128)
            {
                return Results.Json(new { code = "idempotency_key_required" }, statusCode: StatusCodes.Status400BadRequest);
            }

            if (string.IsNullOrWhiteSpace(body.From) || string.IsNullOrWhiteSpace(body.To) || !LegacyPublicApi.TryLegacyAmount(body.Amount, out var amount))
            {
                return Results.Json(new { code = "invalid_request" }, statusCode: StatusCodes.Status400BadRequest);
            }

            var result = db.Transfer(new PedidoTransferencia(tenant, LegacyFormats.AccountNumber(body.From), LegacyFormats.AccountNumber(body.To), amount, body.Description, key));
            return result.Outcome switch
            {
                LegacyOutcome.Created or LegacyOutcome.Replayed => Results.Json(LegacyPublicApi.Transfer(result.Retorno!.Transferencia), statusCode: StatusCodes.Status201Created),
                LegacyOutcome.AccountMissing => Results.Json(new { code = "account_not_found" }, statusCode: StatusCodes.Status404NotFound),
                LegacyOutcome.InsufficientFunds => Results.Json(new { code = "insufficient_funds" }, statusCode: StatusCodes.Status422UnprocessableEntity),
                LegacyOutcome.KeyReused => Results.Json(new { code = "idempotency_key_reused" }, statusCode: StatusCodes.Status409Conflict),
                _ => Results.Json(new { code = "invalid_request" }, statusCode: StatusCodes.Status400BadRequest),
            };
        });

        app.MapGet("/legacy/export", (string? empresa, HttpRequest request) =>
        {
            if (!Authorized(request, apiKey))
            {
                return Results.Json(new { CD_ERRO = "ACESSO_NEGADO" }, statusCode: StatusCodes.Status401Unauthorized);
            }

            return string.IsNullOrWhiteSpace(empresa)
                ? Results.Json(new { CD_ERRO = "EMPRESA_OBRIGATORIA" }, statusCode: StatusCodes.Status400BadRequest)
                : Results.Ok(db.Export(empresa));
        });

        app.MapPost("/legacy/transferir", (PedidoTransferencia pedido, HttpRequest request) =>
        {
            if (!Authorized(request, apiKey))
            {
                return Results.Json(new { CD_ERRO = "ACESSO_NEGADO" }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var result = db.Transfer(pedido);
            return result.Outcome switch
            {
                LegacyOutcome.Created => Results.Json(result.Retorno, statusCode: StatusCodes.Status201Created),
                LegacyOutcome.Replayed => Results.Json(result.Retorno, statusCode: StatusCodes.Status200OK),
                LegacyOutcome.AccountMissing => Results.Json(new { CD_ERRO = "CONTA_INEXISTENTE" }, statusCode: StatusCodes.Status404NotFound),
                LegacyOutcome.InsufficientFunds => Results.Json(new { CD_ERRO = "SALDO_INSUFICIENTE" }, statusCode: StatusCodes.Status422UnprocessableEntity),
                LegacyOutcome.KeyReused => Results.Json(new { CD_ERRO = "CHAVE_REUTILIZADA" }, statusCode: StatusCodes.Status409Conflict),
                _ => Results.Json(new { CD_ERRO = "PEDIDO_INVALIDO" }, statusCode: StatusCodes.Status400BadRequest),
            };
        });

        return app;
    }

    public static void SeedDemo(LegacyDatabase db)
    {
        db.OpenAccount("acme", "42", "Ana Souza");
        db.OpenAccount("acme", "43", "Bruno Lima");
        db.Deposit("acme", "42", 150_000, "DEPOSITO INICIAL");
        db.Deposit("acme", "43", 20_000, "DEPOSITO INICIAL");
        db.OpenAccount("globex", "7", "Carla Dias");
        db.OpenAccount("globex", "8", "Davi Rocha");
        db.Deposit("globex", "7", 5_000, "DEPOSITO INICIAL");
    }

    private static string? Tenant(HttpRequest request) =>
        request.Headers[LegacyPublicApi.TenantHeader].ToString() is { Length: > 0 and <= 64 } tenant ? tenant : null;

    private static IResult TenantRequired() => Results.Json(new { code = "tenant_required" }, statusCode: StatusCodes.Status400BadRequest);

    private static bool Authorized(HttpRequest request, string apiKey) =>
        request.Headers.TryGetValue(ApiKeyHeader, out var given)
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given.ToString()), Encoding.UTF8.GetBytes(apiKey));
}
