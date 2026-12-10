using Lab.Banking;
using Lab.Providers.Payments;

namespace Lab.Providers.Tests;

public sealed class PaymentWebhookTests
{
    private const string Secret = "whsec_unit";
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static async Task<(FakePaymentProcessor Processor, Payment Payment)> ChargedAsync()
    {
        var processor = new FakePaymentProcessor(new Clock(T0));
        return (processor, await processor.ChargeAsync(new PaymentRequest("order-7", 4_200, "GBP", FakePaymentProcessor.Visa), default));
    }

    [Theory]
    [InlineData(PaymentEventKind.Succeeded)]
    [InlineData(PaymentEventKind.Refunded)]
    public async Task A_genuine_webhook_is_read_with_its_payment_reference_amount_and_currency(PaymentEventKind kind)
    {
        var (processor, payment) = await ChargedAsync();
        var (header, body) = processor.Webhook(Secret, kind, payment.PaymentId);

        var parsed = PaymentWebhook.Parse(Secret, header, body, T0).Value;

        parsed.Kind.ShouldBe(kind);
        parsed.PaymentId.ShouldBe(payment.PaymentId);
        parsed.Reference.ShouldBe("order-7");
        parsed.AmountMinor.ShouldBe(4_200);
        parsed.Currency.ShouldBe("GBP");
    }

    [Fact]
    public async Task A_failed_payment_event_is_read_too()
    {
        var processor = new FakePaymentProcessor(new Clock(T0));
        var declined = await processor.ChargeAsync(new PaymentRequest("order-8", 100, "GBP", FakePaymentProcessor.Declined), default);
        var (header, body) = processor.Webhook(Secret, PaymentEventKind.Failed, declined.PaymentId);

        PaymentWebhook.Parse(Secret, header, body, T0).Value.Kind.ShouldBe(PaymentEventKind.Failed);
    }

    [Fact]
    public async Task The_same_delivery_twice_carries_the_same_event_id_so_the_consumer_can_dedupe()
    {
        var (processor, payment) = await ChargedAsync();
        var first = processor.Webhook(Secret, PaymentEventKind.Succeeded, payment.PaymentId);
        var second = processor.Webhook(Secret, PaymentEventKind.Succeeded, payment.PaymentId);

        PaymentWebhook.Parse(Secret, first.Header, first.Body, T0).Value.EventId
            .ShouldBe(PaymentWebhook.Parse(Secret, second.Header, second.Body, T0).Value.EventId);
    }

    [Fact]
    public async Task A_body_changed_after_signing_is_refused_before_it_is_parsed()
    {
        var (processor, payment) = await ChargedAsync();
        var (header, body) = processor.Webhook(Secret, PaymentEventKind.Succeeded, payment.PaymentId);

        PaymentWebhook.Parse(Secret, header, body.Replace("4200", "420000", StringComparison.Ordinal), T0).Error.Code.ShouldBe("webhook.bad_signature");
    }

    [Fact]
    public async Task A_wrong_secret_a_missing_header_and_an_old_timestamp_are_all_refused()
    {
        var (processor, payment) = await ChargedAsync();
        var (header, body) = processor.Webhook(Secret, PaymentEventKind.Succeeded, payment.PaymentId);

        PaymentWebhook.Parse("whsec_other", header, body, T0).Error.Code.ShouldBe("webhook.bad_signature");
        PaymentWebhook.Parse(Secret, null, body, T0).Error.Code.ShouldBe("webhook.bad_signature");
        PaymentWebhook.Parse(Secret, header, body, T0.AddMinutes(6)).Error.Code.ShouldBe("webhook.bad_signature");
        PaymentWebhook.Parse(Secret, header, body, T0.AddMinutes(4)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task During_a_secret_rotation_a_header_with_two_signatures_verifies_with_either_secret()
    {
        var (processor, payment) = await ChargedAsync();
        var (_, body) = processor.Webhook(Secret, PaymentEventKind.Succeeded, payment.PaymentId);
        var old = WebhookSignature.Sign("whsec_old", T0, body);
        var current = WebhookSignature.Sign("whsec_new", T0, body);
        var both = $"{old},v1={current.Split("v1=")[1]}";

        PaymentWebhook.Parse("whsec_new", both, body, T0).IsSuccess.ShouldBeTrue();
        PaymentWebhook.Parse("whsec_old", both, body, T0).IsSuccess.ShouldBeTrue();
        PaymentWebhook.Parse("whsec_neither", both, body, T0).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void An_event_type_we_do_not_handle_is_reported_so_the_caller_acknowledges_it_and_moves_on()
    {
        const string body = """{"id":"evt_1","type":"customer.created","data":{"object":{"id":"cus_1"}}}""";

        PaymentWebhook.Parse(Secret, WebhookSignature.Sign(Secret, T0, body), body, T0).Error.Code.ShouldBe("webhook.unsupported_type");
    }

    [Fact]
    public void A_validly_signed_but_malformed_body_is_a_validation_error_not_a_crash()
    {
        const string notJson = "not json";
        const string noData = """{"id":"evt_1","type":"payment_intent.succeeded"}""";

        PaymentWebhook.Parse(Secret, WebhookSignature.Sign(Secret, T0, notJson), notJson, T0).Error.Code.ShouldBe("webhook.malformed");
        PaymentWebhook.Parse(Secret, WebhookSignature.Sign(Secret, T0, noData), noData, T0).Error.Code.ShouldBe("webhook.malformed");
    }
}
