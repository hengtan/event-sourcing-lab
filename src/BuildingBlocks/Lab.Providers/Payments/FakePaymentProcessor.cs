using System.Text.Json.Nodes;
using Lab.Banking;

namespace Lab.Providers.Payments;

/// <summary>
/// A card processor shaped like Stripe in test mode. It knows two payment methods: <see cref="Visa"/> succeeds and <see cref="Declined"/> is refused with card_declined,
/// the same tokens Stripe's test mode uses. Idempotency follows Stripe too: the same reference returns the same object and the same reference with other data is an error.
/// </summary>
public sealed class FakePaymentProcessor(TimeProvider time) : IPaymentProcessor
{
    public const string Visa = "pm_card_visa";

    public const string Declined = "pm_card_chargeDeclined";

    private readonly object _gate = new();
    private readonly Dictionary<string, (PaymentRequest Request, Payment Payment)> _charges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Refund> _refunds = new(StringComparer.Ordinal);
    private int _sequence;
    private int _failNext;

    public int MoneyMovements { get; private set; }

    public void FailNext(int count)
    {
        lock (_gate)
        {
            _failNext = count;
        }
    }

    public Task<Payment> ChargeAsync(PaymentRequest request, CancellationToken ct)
    {
        lock (_gate)
        {
            MaybeFail();
            if (_charges.TryGetValue(request.Reference, out var existing))
            {
                if (existing.Request != request)
                {
                    throw new ProviderRejectedException("idempotency_error", "The reference was used before with different parameters.");
                }

                return Task.FromResult(existing.Payment);
            }

            var declined = request.PaymentMethod == Declined;
            var payment = new Payment(
                $"pi_{++_sequence:D6}", request.Reference, declined ? PaymentStatus.Failed : PaymentStatus.Succeeded, request.AmountMinor,
                request.Currency.ToUpperInvariant(), declined ? "card_declined" : null);
            _charges[request.Reference] = (request, payment);
            MoneyMovements += declined ? 0 : 1;
            return Task.FromResult(payment);
        }
    }

    public Task<Refund> RefundAsync(string paymentId, string reference, long? amountMinor, CancellationToken ct)
    {
        lock (_gate)
        {
            MaybeFail();
            if (_refunds.TryGetValue(reference, out var existing))
            {
                return Task.FromResult(existing);
            }

            var charge = _charges.Values.Select(c => c.Payment).FirstOrDefault(p => p.PaymentId == paymentId)
                ?? throw new ProviderRejectedException("resource_missing", $"No such payment: {paymentId}.");
            if (charge.Status != PaymentStatus.Succeeded)
            {
                throw new ProviderRejectedException("charge_not_refundable", "Only a succeeded payment can be refunded.");
            }

            var amount = amountMinor ?? charge.AmountMinor;
            if (amount <= 0 || amount > charge.AmountMinor)
            {
                throw new ProviderRejectedException("amount_too_large", "The refund is larger than the payment.");
            }

            var refund = new Refund($"re_{++_sequence:D6}", paymentId, reference, amount, "succeeded");
            _refunds[reference] = refund;
            MoneyMovements++;
            return Task.FromResult(refund);
        }
    }

    /// <summary>What the processor would POST to our webhook endpoint, with the signature header it would send.</summary>
    public (string Header, string Body) Webhook(string secret, PaymentEventKind kind, string paymentId)
    {
        Payment payment;
        lock (_gate)
        {
            payment = _charges.Values.Select(c => c.Payment).First(p => p.PaymentId == paymentId);
        }

        var at = time.GetUtcNow();
        var type = kind switch
        {
            PaymentEventKind.Succeeded => "payment_intent.succeeded",
            PaymentEventKind.Failed => "payment_intent.payment_failed",
            _ => "charge.refunded",
        };
        var metadata = new JsonObject { ["reference"] = payment.Reference };
        var obj = kind == PaymentEventKind.Refunded
            ? new JsonObject
            {
                ["id"] = $"ch_{paymentId}", ["payment_intent"] = paymentId, ["amount_refunded"] = payment.AmountMinor,
                ["currency"] = payment.Currency.ToLowerInvariant(), ["metadata"] = metadata,
            }
            : new JsonObject { ["id"] = paymentId, ["amount"] = payment.AmountMinor, ["currency"] = payment.Currency.ToLowerInvariant(), ["metadata"] = metadata };
        var body = new JsonObject { ["id"] = $"evt_{paymentId}_{kind}", ["type"] = type, ["data"] = new JsonObject { ["object"] = obj } }.ToJsonString();
        return (WebhookSignature.Sign(secret, at, body), body);
    }

    private void MaybeFail()
    {
        if (_failNext > 0)
        {
            _failNext--;
            throw new ProviderUnavailableException("The payment processor is not answering.");
        }
    }
}
