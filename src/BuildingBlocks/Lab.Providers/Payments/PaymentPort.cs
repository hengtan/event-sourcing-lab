using System.Globalization;
using System.Text.Json.Nodes;
using Lab.Banking;
using Lab.SharedKernel;

namespace Lab.Providers.Payments;

public enum PaymentStatus
{
    Succeeded,
    Failed,
    RequiresAction,
}

/// <summary>The reference is ours and doubles as the processor's idempotency key. The payment method is a token: a card number never touches this code.</summary>
public sealed record PaymentRequest(string Reference, long AmountMinor, string Currency, string PaymentMethod, string? Description = null);

public sealed record Payment(string PaymentId, string Reference, PaymentStatus Status, long AmountMinor, string Currency, string? FailureCode);

public sealed record Refund(string RefundId, string PaymentId, string Reference, long AmountMinor, string Status);

/// <summary>
/// Provider-neutral card payments. Charging twice with the same reference returns the same payment and moves the money once.
/// Reusing a reference with different data is refused, never silently accepted.
/// </summary>
public interface IPaymentProcessor
{
    Task<Payment> ChargeAsync(PaymentRequest request, CancellationToken ct);

    /// <summary>Refunds the whole payment, or <paramref name="amountMinor"/> of it. The reference makes the refund idempotent.</summary>
    Task<Refund> RefundAsync(string paymentId, string reference, long? amountMinor, CancellationToken ct);
}

public enum PaymentEventKind
{
    Succeeded,
    Failed,
    Refunded,
}

public sealed record PaymentEvent(string EventId, PaymentEventKind Kind, string PaymentId, string? Reference, long AmountMinor, string Currency);

/// <summary>
/// Reads a processor webhook the way Stripe documents it: the header carries <c>t=</c> and <c>v1=</c>, and the signature covers <c>{t}.{body}</c> with HMAC-SHA256.
/// The signature is checked before a single field is read, so a forged event never gets as far as parsing.
/// </summary>
public static class PaymentWebhook
{
    public const string Header = "Stripe-Signature";

    public static Result<PaymentEvent> Parse(string secret, string? header, string body, DateTimeOffset now)
    {
        if (!WebhookSignature.Verify(secret, header, body, now))
        {
            return Error.Unauthorized("webhook.bad_signature", "The webhook signature is missing, wrong or too old.");
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body);
        }
        catch (System.Text.Json.JsonException)
        {
            return Error.Validation("webhook.malformed", "The webhook body is not valid JSON.");
        }

        var type = root?["type"]?.GetValue<string>();
        var id = root?["id"]?.GetValue<string>();
        var data = root?["data"]?["object"];
        if (type is null || id is null || data is null)
        {
            return Error.Validation("webhook.malformed", "The webhook body is not an event.");
        }

        return type switch
        {
            "payment_intent.succeeded" => Build(id, PaymentEventKind.Succeeded, data["id"], data, data["amount"]),
            "payment_intent.payment_failed" => Build(id, PaymentEventKind.Failed, data["id"], data, data["amount"]),
            "charge.refunded" => Build(id, PaymentEventKind.Refunded, data["payment_intent"], data, data["amount_refunded"]),
            _ => Error.BusinessRule("webhook.unsupported_type", $"The event type '{type}' is not handled. Acknowledge it and move on."),
        };
    }

    private static Result<PaymentEvent> Build(string eventId, PaymentEventKind kind, JsonNode? paymentId, JsonNode data, JsonNode? amount)
    {
        if (paymentId is null || amount is null)
        {
            return Error.Validation("webhook.malformed", "The event has no payment or amount.");
        }

        return new PaymentEvent(
            eventId, kind, paymentId.GetValue<string>(), data["metadata"]?["reference"]?.GetValue<string>(), amount.GetValue<long>(),
            (data["currency"]?.GetValue<string>() ?? string.Empty).ToUpper(CultureInfo.InvariantCulture));
    }
}
