using System.Net;
using Lab.Banking;
using Lab.Providers.Aggregation;
using Lab.Providers.Payments;
using Lab.Providers.Verification;

namespace Lab.Providers.Tests;

internal sealed class TimeoutAfterSendHandler : HttpMessageHandler
{
    public int Sent { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Sent++;
        throw new TaskCanceledException("The request was sent and no answer came back in time.");
    }
}

/// <summary>An answer that is not a definite outcome never becomes a succeeded or a failed payment, and never a default balance.</summary>
public sealed class StripeFailClosedTests
{
    private static readonly PaymentRequest Request = new("order-42", 2_500, "GBP", FakePaymentProcessor.Visa, "Order 42");

    private static StripePaymentProcessor Adapter(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri(StripePaymentProcessor.BaseUrl) }, "sk_test_unit");

    private static StripePaymentProcessor Answering(HttpStatusCode status, string body) => Adapter(new StubHandler((_, _) => (status, body)));

    [Theory]
    [InlineData("requires_capture")]
    [InlineData("requires_confirmation")]
    [InlineData("something_new")]
    public async Task An_intent_status_the_adapter_does_not_know_is_an_unknown_outcome_and_not_a_failure(string status)
    {
        var ex = await Should.ThrowAsync<ProviderOutcomeUnknownException>(() =>
            Answering(HttpStatusCode.OK, $$"""{"id":"pi_1","status":"{{status}}","amount":2500,"currency":"gbp"}""").ChargeAsync(Request, default));

        ex.Reason.ShouldBe("unknown_status");
    }

    [Fact]
    public async Task A_processing_intent_is_pending_and_not_failed()
    {
        var payment = await Answering(HttpStatusCode.OK, """{"id":"pi_1","status":"processing","amount":2500,"currency":"gbp"}""").ChargeAsync(Request, default);

        payment.Status.ShouldBe(PaymentStatus.Processing);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"status":"succeeded","amount":2500,"currency":"gbp"}""")]
    [InlineData("""{"id":"pi_1","status":"succeeded","currency":"gbp"}""")]
    [InlineData("""{"id":"pi_1","status":"succeeded","amount":"lots","currency":"gbp"}""")]
    public async Task A_success_with_a_garbage_body_is_an_unknown_outcome(string body)
    {
        var ex = await Should.ThrowAsync<ProviderOutcomeUnknownException>(() => Answering(HttpStatusCode.OK, body).ChargeAsync(Request, default));

        ex.Reason.ShouldBe("unreadable_body");
    }

    [Fact]
    public async Task A_succeeded_intent_for_another_amount_is_an_unknown_outcome_and_not_a_success()
    {
        var ex = await Should.ThrowAsync<ProviderOutcomeUnknownException>(() =>
            Answering(HttpStatusCode.OK, """{"id":"pi_1","status":"succeeded","amount":2400,"currency":"gbp"}""").ChargeAsync(Request, default));

        ex.Reason.ShouldBe("mismatched_body");
    }

    [Fact]
    public async Task A_timeout_after_the_charge_went_out_is_unavailable_so_it_is_retried_with_the_same_reference()
    {
        var handler = new TimeoutAfterSendHandler();

        await Should.ThrowAsync<ProviderUnavailableException>(() => Adapter(handler).ChargeAsync(Request, default));

        handler.Sent.ShouldBe(1);
    }

    [Fact]
    public async Task A_redirect_is_neither_a_success_nor_a_refusal()
    {
        var ex = await Should.ThrowAsync<ProviderOutcomeUnknownException>(() => Answering(HttpStatusCode.Found, "{}").ChargeAsync(Request, default));

        ex.Reason.ShouldBe("unexpected_http");
    }

    [Fact]
    public async Task A_refund_without_an_amount_is_an_unknown_outcome()
    {
        await Should.ThrowAsync<ProviderOutcomeUnknownException>(() =>
            Answering(HttpStatusCode.OK, """{"id":"re_1","status":"succeeded"}""").RefundAsync("pi_1", "refund-1", null, default));
    }
}

public sealed class PlaidFailClosedTests
{
    private static PlaidAggregator Answering(string body) =>
        new(new HttpClient(new StubHandler((_, _) => (HttpStatusCode.OK, body))) { BaseAddress = new Uri(PlaidAggregator.SandboxBaseUrl) }, "client-id", "secret", TimeSpan.Zero);

    [Fact]
    public async Task An_account_without_a_current_balance_is_an_unknown_outcome_and_never_zero()
    {
        await Should.ThrowAsync<ProviderOutcomeUnknownException>(() => Answering("""
            {"accounts":[{"account_id":"a1","name":"Checking","type":"depository","balances":{"available":100,"iso_currency_code":"GBP"}}]}
            """).GetAccountsAsync("access", default));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"accounts":[{"account_id":"a1","name":"Checking","type":"depository","balances":{"current":"many"}}]}""")]
    [InlineData("""{"accounts":[{"account_id":"a1","name":"Checking","type":"depository","balances":{"current":1e30}}]}""")]
    public async Task A_garbage_accounts_body_is_an_unknown_outcome(string body)
    {
        await Should.ThrowAsync<ProviderOutcomeUnknownException>(() => Answering(body).GetAccountsAsync("access", default));
    }

    [Fact]
    public async Task A_sync_page_without_its_cursor_is_an_unknown_outcome()
    {
        await Should.ThrowAsync<ProviderOutcomeUnknownException>(() => Answering("""{"added":[],"removed":[],"has_more":false}""").SyncTransactionsAsync("access", null, default));
    }

    [Fact]
    public async Task A_timeout_after_send_is_unavailable()
    {
        var aggregator = new PlaidAggregator(new HttpClient(new TimeoutAfterSendHandler()) { BaseAddress = new Uri(PlaidAggregator.SandboxBaseUrl) }, "client-id", "secret", TimeSpan.Zero);

        await Should.ThrowAsync<ProviderUnavailableException>(() => aggregator.GetAccountsAsync("access", default));
    }
}

public sealed class WebhookFailClosedTests
{
    private const string Secret = "whsec_unit";
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static (string Header, string Body) Signed(string body) => (WebhookSignature.Sign(Secret, T0, body), body);

    [Theory]
    [InlineData("""{"id":"evt_1","type":"payment_intent.succeeded","data":{"object":{"id":"pi_1","amount":"lots","currency":"gbp"}}}""")]
    [InlineData("""{"id":"evt_1","type":"payment_intent.succeeded","data":{"object":{"id":"pi_1","amount":2500}}}""")]
    [InlineData("""{"id":"evt_1","type":"payment_intent.succeeded","data":{"object":{"id":7,"amount":2500,"currency":"gbp"}}}""")]
    public void A_signed_payment_event_with_an_unreadable_field_is_malformed_and_never_a_crash(string json)
    {
        var (header, body) = Signed(json);

        PaymentWebhook.Parse(Secret, header, body, T0).Error.Code.ShouldBe("webhook.malformed");
    }

    [Fact]
    public void A_signed_payment_event_of_an_unknown_type_is_reported_as_unsupported()
    {
        var (header, body) = Signed("""{"id":"evt_1","type":"charge.dispute.created","data":{"object":{"id":"dp_1"}}}""");

        PaymentWebhook.Parse(Secret, header, body, T0).Error.Code.ShouldBe("webhook.unsupported_type");
    }

    [Theory]
    [InlineData("""{"eventId":"e1","reference":"r1","status":99,"occurredAt":"2026-12-10T12:00:00Z"}""")]
    [InlineData("""{"eventId":"e1","reference":"r1","status":1,"occurredAt":"2026-12-10T12:00:00Z"}""")]
    [InlineData("""{"eventId":"e1","reference":"r1","status":"Escalated","occurredAt":"2026-12-10T12:00:00Z"}""")]
    public void A_signed_verification_event_with_a_status_this_code_does_not_know_is_malformed(string json)
    {
        var (header, body) = Signed(json);

        VerificationWebhook.Parse(Secret, header, body, T0).Error.Code.ShouldBe("webhook.malformed");
    }
}
