using System.Net;
using System.Text;
using Lab.Providers.Aggregation;
using Lab.Providers.Payments;

namespace Lab.Providers.Tests;

internal sealed class StubHandler(Func<HttpRequestMessage, string, (HttpStatusCode Status, string Body)> respond) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string Body)> Calls { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        Calls.Add((request, body));
        var (status, text) = respond(request, body);
        return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    }
}

/// <summary>
/// The adapters are written from the providers' public documentation. These tests feed them responses in the documented shape, so the mapping is proven.
/// Whether the real providers still answer in that shape is not: that is what the sandbox contract runs are for.
/// </summary>
public sealed class StripeAdapterTests
{
    private static readonly PaymentRequest Request = new("order-42", 2_500, "GBP", FakePaymentProcessor.Visa, "Order 42");

    private static StripePaymentProcessor Adapter(StubHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri(StripePaymentProcessor.BaseUrl) }, "sk_test_unit");

    [Fact]
    public async Task A_succeeded_intent_maps_and_the_request_carries_the_reference_as_the_idempotency_key()
    {
        var handler = new StubHandler((_, _) => (HttpStatusCode.OK, """{"id":"pi_1","status":"succeeded","amount":2500,"currency":"gbp"}"""));

        var payment = await Adapter(handler).ChargeAsync(Request, default);

        payment.ShouldBe(new Payment("pi_1", "order-42", PaymentStatus.Succeeded, 2_500, "GBP", null));
        var (sent, body) = handler.Calls.Single();
        sent.RequestUri!.AbsolutePath.ShouldBe("/v1/payment_intents");
        sent.Headers.GetValues("Idempotency-Key").Single().ShouldBe("order-42");
        sent.Headers.Authorization!.Scheme.ShouldBe("Bearer");
        sent.Headers.Authorization.Parameter.ShouldBe("sk_test_unit");
        body.ShouldContain("amount=2500");
        body.ShouldContain("currency=gbp");
        body.ShouldContain("payment_method=pm_card_visa");
        body.ShouldContain("confirm=true");
        body.ShouldContain("metadata%5Breference%5D=order-42");
    }

    [Fact]
    public async Task A_declined_card_comes_back_as_a_failed_payment_and_not_an_exception()
    {
        var handler = new StubHandler((_, _) => (HttpStatusCode.PaymentRequired,
            """{"error":{"type":"card_error","code":"card_declined","message":"Your card was declined.","payment_intent":{"id":"pi_2","status":"requires_payment_method","amount":2500,"currency":"gbp"}}}"""));

        var payment = await Adapter(handler).ChargeAsync(Request, default);

        payment.Status.ShouldBe(PaymentStatus.Failed);
        payment.FailureCode.ShouldBe("card_declined");
        payment.PaymentId.ShouldBe("pi_2");
    }

    [Fact]
    public async Task A_reused_key_with_other_data_is_a_rejection_with_the_idempotency_code()
    {
        var handler = new StubHandler((_, _) => (HttpStatusCode.BadRequest,
            """{"error":{"type":"idempotency_error","message":"Keys for idempotent requests can only be used with the same parameters."}}"""));

        var ex = await Should.ThrowAsync<ProviderRejectedException>(() => Adapter(handler).ChargeAsync(Request, default));

        ex.Code.ShouldBe("idempotency_error");
    }

    [Fact]
    public async Task A_server_error_and_a_dead_network_are_both_unavailable_so_the_caller_retries_with_the_same_reference()
    {
        await Should.ThrowAsync<ProviderUnavailableException>(
            () => Adapter(new StubHandler((_, _) => (HttpStatusCode.ServiceUnavailable, "{}"))).ChargeAsync(Request, default));
        var dead = new StripePaymentProcessor(new HttpClient(new ThrowingHandler()) { BaseAddress = new Uri(StripePaymentProcessor.BaseUrl) }, "sk_test_unit");

        await Should.ThrowAsync<ProviderUnavailableException>(() => dead.ChargeAsync(Request, default));
    }

    [Fact]
    public async Task A_refund_maps_and_carries_its_own_idempotency_key()
    {
        var handler = new StubHandler((_, _) => (HttpStatusCode.OK, """{"id":"re_1","status":"succeeded","amount":1000,"payment_intent":"pi_1"}"""));

        var refund = await Adapter(handler).RefundAsync("pi_1", "refund-42", 1_000, default);

        refund.ShouldBe(new Refund("re_1", "pi_1", "refund-42", 1_000, "succeeded"));
        handler.Calls.Single().Request.Headers.GetValues("Idempotency-Key").Single().ShouldBe("refund-42");
        handler.Calls.Single().Body.ShouldContain("payment_intent=pi_1");
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused");
    }
}

public sealed class PlaidAdapterTests
{
    private static PlaidAggregator Adapter(StubHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri(PlaidAggregator.SandboxBaseUrl) }, "client-id", "secret", TimeSpan.Zero);

    [Fact]
    public async Task Accounts_map_to_minor_units_and_every_call_carries_the_credentials_in_the_body()
    {
        var handler = new StubHandler((_, _) => (HttpStatusCode.OK, """
            {"accounts":[{"account_id":"a1","name":"Plaid Checking","mask":"0000","type":"depository",
              "balances":{"current":110.5,"available":100,"iso_currency_code":"GBP"}}],"request_id":"r"}
            """));

        var accounts = await Adapter(handler).GetAccountsAsync("access-1", default);

        accounts.ShouldHaveSingleItem().ShouldBe(new AggregatedAccount("a1", "Plaid Checking", "0000", "depository", "GBP", 11_050, 10_000));
        handler.Calls.Single().Body.ShouldContain("\"client_id\":\"client-id\"");
        handler.Calls.Single().Body.ShouldContain("\"access_token\":\"access-1\"");
    }

    [Fact]
    public async Task Plaid_reports_money_out_as_positive_and_we_report_it_as_negative()
    {
        var handler = new StubHandler((_, _) => (HttpStatusCode.OK, """
            {"added":[
               {"transaction_id":"t1","account_id":"a1","amount":89.4,"date":"2026-12-03","name":"Grocery","iso_currency_code":"GBP"},
               {"transaction_id":"t2","account_id":"a1","amount":-2500,"date":"2026-12-01","name":"Salary","iso_currency_code":"GBP"}],
             "modified":[],"removed":[{"transaction_id":"t0"}],"next_cursor":"cur-2","has_more":true}
            """));

        var sync = await Adapter(handler).SyncTransactionsAsync("access-1", "cur-1", default);

        sync.Added[0].AmountMinor.ShouldBe(-8_940);
        sync.Added[1].AmountMinor.ShouldBe(250_000);
        sync.Added[0].Date.ShouldBe(new DateOnly(2026, 12, 3));
        sync.Removed.ShouldBe(["t0"]);
        sync.NextCursor.ShouldBe("cur-2");
        sync.HasMore.ShouldBeTrue();
        handler.Calls.Single().Body.ShouldContain("\"cursor\":\"cur-1\"");
    }

    [Fact]
    public async Task A_not_ready_product_is_retried_and_then_succeeds()
    {
        var calls = 0;
        var handler = new StubHandler((_, _) => ++calls < 3
            ? (HttpStatusCode.BadRequest, """{"error_code":"PRODUCT_NOT_READY","error_message":"not ready"}""")
            : (HttpStatusCode.OK, """{"added":[],"modified":[],"removed":[],"next_cursor":"c","has_more":false}"""));

        var sync = await Adapter(handler).SyncTransactionsAsync("access-1", null, default);

        sync.NextCursor.ShouldBe("c");
        calls.ShouldBe(3);
    }

    [Fact]
    public async Task An_error_body_becomes_a_rejection_with_plaids_code_and_a_5xx_becomes_unavailable()
    {
        var rejected = new StubHandler((_, _) => (HttpStatusCode.BadRequest, """{"error_code":"INVALID_ACCESS_TOKEN","error_message":"nope"}"""));
        var down = new StubHandler((_, _) => (HttpStatusCode.BadGateway, "{}"));

        (await Should.ThrowAsync<ProviderRejectedException>(() => Adapter(rejected).GetAccountsAsync("x", default))).Code.ShouldBe("INVALID_ACCESS_TOKEN");
        await Should.ThrowAsync<ProviderUnavailableException>(() => Adapter(down).GetAccountsAsync("x", default));
    }
}
