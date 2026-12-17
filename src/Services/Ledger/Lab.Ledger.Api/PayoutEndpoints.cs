using System.Text.Json;
using Lab.Application;
using Lab.Auth;
using Lab.Banking;
using Lab.Ledger.Application;
using Lab.Ledger.Contracts;
using Lab.Ledger.Infrastructure;
using Lab.SharedKernel;
using Lab.Web;

namespace Lab.Ledger.Api;

public static partial class LedgerEndpoints
{
    private static void MapPayoutEndpoints(IEndpointRouteBuilder app)
    {
        var payouts = app.MapGroup("/payouts").WithTags("Payouts").RequireCustomer().AddEndpointFilter(AdmitCallerTenant).ProducesProblem(StatusCodes.Status403Forbidden);
        payouts.MapPost("/", RequestPayoutAsync).WithName("requestPayout").RequiresIdempotencyKey().WithDurableIdempotency()
            .Produces<PayoutResponse>(StatusCodes.Status201Created).ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status409Conflict);
        payouts.MapGet("/{id:guid}", GetPayoutAsync).WithName("getPayout")
            .Produces<PayoutResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        payouts.MapPost("/{id:guid}/advance", AdvancePayoutAsync).WithName("advancePayout").RequiresIdempotencyKey().WithDurableIdempotency()
            .Produces<PayoutResponse>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        app.MapPost("/webhooks/bank", BankWebhookAsync).AllowAnonymous().ExcludeFromDescription();
        app.MapPost("/webhooks/bank/{provider}", ProviderWebhookAsync).AllowAnonymous().ExcludeFromDescription();
    }

    private static async Task<IResult> RequestPayoutAsync(
        RequestPayoutRequest body, HttpContext http, ICommandHandler<RequestPayoutCommand, Guid> handler, ILedgerQueries queries, IConfiguration configuration, CancellationToken ct)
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

        var result = await handler.HandleAsync(new RequestPayoutCommand(tenant, body.CustomerId, body.Currency, body.AmountMinor, body.Destination, key), ct);
        return result.IsFailure
            ? result.Error.ToProblem()
            : Results.Created($"/payouts/{result.Value}", await queries.PayoutAsync(result.Value, KeyedSteps.RequestPayout, key, ct));
    }

    private static async Task<IResult> GetPayoutAsync(Guid id, HttpContext http, ILedgerQueries queries, IConfiguration configuration, CancellationToken ct)
    {
        var view = await queries.PayoutAsync(id, ct);
        return view is null ? NotFound("Payout", id) : Guard(http, configuration, view.TenantId, view.CustomerId) ?? Results.Ok(view);
    }

    private static async Task<IResult> AdvancePayoutAsync(
        Guid id, HttpContext http, ICommandHandler<AdvancePayoutCommand, Unit> handler, ILedgerQueries queries, IConfiguration configuration, CancellationToken ct)
    {
        if (!http.Request.TryGetIdempotencyKey(out var key))
        {
            return LabWebExtensions.MissingIdempotencyKey();
        }

        var view = await queries.PayoutAsync(id, ct);
        if (view is null)
        {
            return NotFound("Payout", id);
        }

        if (Guard(http, configuration, view.TenantId, view.CustomerId) is { } refused)
        {
            return refused;
        }

        var result = await handler.HandleAsync(new AdvancePayoutCommand(id, key), ct);
        return result.IsFailure ? result.Error.ToProblem() : Results.Ok(await queries.PayoutAsync(id, KeyedSteps.AdvancePayout, key, ct));
    }

    /// <summary>
    /// The bank's webhook. It is anonymous because the signature is the credential: the secret signs the body together with its timestamp.
    /// An unknown payout or a contradicting report is acknowledged (so the bank stops retrying) and left for reconciliation; only a transient fault asks for a retry.
    /// </summary>
    private static Task<IResult> BankWebhookAsync(
        HttpContext http, ICommandHandler<ApplyBankEventCommand, Unit> handler, IConfiguration configuration, TimeProvider time, CancellationToken ct) =>
        ApplyWebhookAsync(
            http, handler, [.. new[] { configuration["Bank:WebhookSecret"], configuration["Bank:WebhookSecretPrevious"] }.Where(s => !string.IsNullOrEmpty(s)).Select(s => s!)],
            provider: null, time, ct);

    /// <summary>
    /// The webhook of one provider when each tenant has its own bank. It is checked with that provider's own secret, and it can only move
    /// payouts of tenants routed to that provider: one bank can never settle another bank's payout.
    /// </summary>
    private static Task<IResult> ProviderWebhookAsync(
        string provider, HttpContext http, ICommandHandler<ApplyBankEventCommand, Unit> handler, BankConfiguration banks, TimeProvider time, CancellationToken ct)
    {
        var settings = banks.Mode == BankTopology.Routed
            ? banks.Providers.FirstOrDefault(p => string.Equals(p.Name, provider, StringComparison.OrdinalIgnoreCase))
            : null;
        return ApplyWebhookAsync(http, handler, settings?.WebhookSecrets ?? [], settings?.Name, time, ct);
    }

    private static async Task<IResult> ApplyWebhookAsync(
        HttpContext http, ICommandHandler<ApplyBankEventCommand, Unit> handler, IReadOnlyList<string> secrets, string? provider, TimeProvider time, CancellationToken ct)
    {
        if (secrets.Count == 0)
        {
            return Error.Failure("webhook.not_configured", "Webhooks are not enabled: no secret is configured.").ToProblem(StatusCodes.Status503ServiceUnavailable);
        }

        using var reader = new StreamReader(http.Request.Body);
        var body = await reader.ReadToEndAsync(ct);
        var header = http.Request.Headers[WebhookSignature.Header].ToString();
        if (!secrets.Any(secret => WebhookSignature.Verify(secret, header, body, time.GetUtcNow())))
        {
            return Error.Unauthorized("webhook.invalid_signature", "The signature is missing, wrong or too old.").ToProblem();
        }

        BankEvent? evt;
        try
        {
            evt = JsonSerializer.Deserialize<BankEvent>(body, BankJson.Options);
        }
        catch (JsonException)
        {
            evt = null;
        }

        if (evt is null || string.IsNullOrWhiteSpace(evt.EventId) || string.IsNullOrWhiteSpace(evt.Reference))
        {
            return Error.Validation("webhook.invalid_body", "The webhook body is not a bank event.").ToProblem();
        }

        var result = await handler.HandleAsync(new ApplyBankEventCommand(
            evt.Type, evt.Reference, evt.TransferId, evt.AmountMinor, evt.Currency, provider is null ? evt.EventId : $"{provider}:{evt.EventId}", provider), ct);
        if (result.IsSuccess)
        {
            return Results.Ok(new { received = true });
        }

        return result.Error.Code is "aggregate.concurrency" or "idempotency.in_progress"
            ? result.Error.ToProblem(StatusCodes.Status503ServiceUnavailable)
            : Results.Ok(new { received = true, applied = false, code = result.Error.Code });
    }
}
