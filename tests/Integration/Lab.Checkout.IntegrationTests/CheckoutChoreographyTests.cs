using System.Diagnostics;
using System.Net;
using Lab.Checkout.Contracts;
using Lab.Invoices;
using Lab.SharedKernel;
using Lab.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Lab.Checkout.IntegrationTests.CheckoutHarness;

namespace Lab.Checkout.IntegrationTests;

public class CheckoutChoreographyTests
{
    private sealed class FlakyInvoiceIssuer(int failures) : IInvoiceIssuer
    {
        private int _calls;

        public int Calls => _calls;

        public Task<string> IssueAsync(Guid orderId, decimal amount, CancellationToken ct) =>
            Interlocked.Increment(ref _calls) <= failures
                ? throw new InvalidOperationException("tax authority is down")
                : Task.FromResult("NF-" + orderId.ToString("N")[..8].ToUpperInvariant());
    }

    [RequiresCheckoutInfraFact]
    public async Task Happy_flow_order_created_stock_reserved_payment_approved_invoice_issued_order_completed()
    {
        await using var checkout = await CheckoutHarness.StartAsync();
        await checkout.SeedStockAsync("sku-a", 10);

        var id = await checkout.PlaceOrderAsync("sku-a", quantity: 2, unitPrice: 100m);

        var order = await checkout.OrderInAsync(id, "Completed");
        order.Total.ShouldBe(200m);
        (await GetOrNullAsync<PaymentResponse>(checkout.Payments, $"/payments/{id}"))!.Status.ShouldBe("Approved");
        (await GetOrNullAsync<InvoiceResponse>(checkout.Invoices, $"/invoices/{id}"))!.Amount.ShouldBe(200m);
        var notifications = await Eventually.AsyncValue(async () =>
            await GetOrNullAsync<List<NotificationResponse>>(checkout.Notifications, $"/notifications/{id}") is { Count: > 0 } n ? n : null);
        notifications.Single().Kind.ShouldBe("order.completed");
        (await checkout.StockAsync("sku-a")).ShouldBe(8);
    }

    [RequiresCheckoutInfraFact]
    public async Task Out_of_stock_cancels_the_order_by_event_and_nothing_is_charged()
    {
        await using var checkout = await CheckoutHarness.StartAsync();
        await checkout.SeedStockAsync("sku-b", 1);

        var id = await checkout.PlaceOrderAsync("sku-b", quantity: 2, unitPrice: 50m);

        var order = await checkout.OrderInAsync(id, "Cancelled");
        order.Reason.ShouldBe("out_of_stock:sku-b");
        (await GetOrNullAsync<PaymentResponse>(checkout.Payments, $"/payments/{id}")).ShouldBeNull();
        (await checkout.StockAsync("sku-b")).ShouldBe(1);
        var notifications = await Eventually.AsyncValue(async () =>
            await GetOrNullAsync<List<NotificationResponse>>(checkout.Notifications, $"/notifications/{id}") is { Count: > 0 } n ? n : null);
        notifications.Single().Kind.ShouldBe("order.cancelled");
    }

    [RequiresCheckoutInfraFact]
    public async Task A_declined_payment_cancels_the_order_and_the_reservation_is_compensated()
    {
        await using var checkout = await CheckoutHarness.StartAsync(paymentLimit: 1_000m);
        await checkout.SeedStockAsync("sku-c", 10);

        var id = await checkout.PlaceOrderAsync("sku-c", quantity: 3, unitPrice: 500m);

        var order = await checkout.OrderInAsync(id, "Cancelled");
        order.Reason.ShouldBe("payment_declined:limit_exceeded");
        (await GetOrNullAsync<PaymentResponse>(checkout.Payments, $"/payments/{id}"))!.Status.ShouldBe("Declined");
        await Eventually.Satisfies(() => checkout.StockAsync("sku-c"), stock => stock == 10, TimeSpan.FromSeconds(30));
        (await GetOrNullAsync<InvoiceResponse>(checkout.Invoices, $"/invoices/{id}")).ShouldBeNull();
    }

    [RequiresCheckoutInfraFact]
    public async Task A_retryable_step_that_fails_twice_succeeds_on_the_third_try_without_cancelling_the_paid_order()
    {
        var issuer = new FlakyInvoiceIssuer(failures: 2);
        await using var checkout = await CheckoutHarness.StartAsync(services =>
        {
            services.RemoveAll<IInvoiceIssuer>();
            services.AddSingleton<IInvoiceIssuer>(issuer);
        });
        await checkout.SeedStockAsync("sku-d", 5);

        var id = await checkout.PlaceOrderAsync("sku-d", quantity: 1, unitPrice: 80m);

        await checkout.OrderInAsync(id, "Completed");
        issuer.Calls.ShouldBe(3);
        (await GetOrNullAsync<PaymentResponse>(checkout.Payments, $"/payments/{id}"))!.Status.ShouldBe("Approved");
    }

    [RequiresCheckoutInfraFact]
    public async Task Retrying_the_request_with_the_same_idempotency_key_creates_one_order_and_reserves_once()
    {
        await using var checkout = await CheckoutHarness.StartAsync();
        await checkout.SeedStockAsync("sku-e", 10);
        var id = Guid.NewGuid();

        await checkout.PlaceOrderAsync("sku-e", 2, 10m, id);
        await checkout.PlaceOrderAsync("sku-e", 2, 10m, id);

        await checkout.OrderInAsync(id, "Completed");
        (await checkout.StockAsync("sku-e")).ShouldBe(8);
    }

    [RequiresCheckoutInfraFact]
    public async Task Two_orders_racing_for_the_last_unit_complete_exactly_one()
    {
        await using var checkout = await CheckoutHarness.StartAsync();
        await checkout.SeedStockAsync("sku-f", 1);

        var ids = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => checkout.PlaceOrderAsync("sku-f", 1, 10m)));

        var outcomes = await Task.WhenAll(ids.Select(async id =>
        {
            var order = await Eventually.AsyncValue(async () =>
                await GetOrNullAsync<OrderResponse>(checkout.Orders, $"/orders/{id}") is { Status: "Completed" or "Cancelled" } o ? o : null,
                TimeSpan.FromSeconds(45));
            return order.Status;
        }));

        outcomes.Order().ShouldBe(["Cancelled", "Completed"]);
        (await checkout.StockAsync("sku-f")).ShouldBe(0);
    }

    [RequiresCheckoutInfraFact(LabBroker.Kafka)]
    public async Task Antifraud_joins_late_without_changing_any_other_service_and_replays_the_history()
    {
        await using var checkout = await CheckoutHarness.StartAsync(antifraud: false);
        await checkout.SeedStockAsync("sku-g", 10);
        var id = await checkout.PlaceOrderAsync("sku-g", quantity: 1, unitPrice: 6_000m);
        await checkout.OrderInAsync(id, "Completed");

        await checkout.StartAntifraudAsync();

        var flag = await Eventually.AsyncValue(async () =>
            await GetOrNullAsync<FraudFlagResponse>(checkout.Antifraud!, $"/flags/{id}"), TimeSpan.FromSeconds(45));
        flag.Reason.ShouldBe("high_value");
        flag.Score.ShouldBe(60);
        (await checkout.OrderInAsync(id, "Completed")).Total.ShouldBe(6_000m);
    }

    [RequiresCheckoutInfraFact(LabBroker.ServiceBusSimulated)]
    public async Task Antifraud_joining_late_sees_only_new_orders_because_a_new_subscription_has_no_history()
    {
        await using var checkout = await CheckoutHarness.StartAsync(antifraud: false);
        await checkout.SeedStockAsync("sku-h", 10);
        var before = await checkout.PlaceOrderAsync("sku-h", quantity: 1, unitPrice: 6_000m);
        await checkout.OrderInAsync(before, "Completed");

        await checkout.StartAntifraudAsync();
        var after = await checkout.PlaceOrderAsync("sku-h", quantity: 1, unitPrice: 6_000m);

        var flag = await Eventually.AsyncValue(async () =>
            await GetOrNullAsync<FraudFlagResponse>(checkout.Antifraud!, $"/flags/{after}"), TimeSpan.FromSeconds(45));
        flag.Reason.ShouldBe("high_value");
        await Task.Delay(TimeSpan.FromSeconds(3));
        (await GetOrNullAsync<FraudFlagResponse>(checkout.Antifraud!, $"/flags/{before}")).ShouldBeNull();
        (await checkout.OrderInAsync(before, "Completed")).Total.ShouldBe(6_000m);
    }

    [RequiresCheckoutInfraFact]
    public async Task Erasing_a_customer_makes_the_email_unreadable_in_the_topic_the_tables_and_the_api()
    {
        const string email = "ana.privacy@example.com";
        await using var checkout = await CheckoutHarness.StartAsync();
        await checkout.SeedStockAsync("sku-pii", 5);
        var customer = Guid.NewGuid();
        var id = await checkout.PlaceOrderAsync("sku-pii", quantity: 1, unitPrice: 10m, customerId: customer, email: email);
        await checkout.OrderInAsync(id, "Completed");
        var before = await Eventually.AsyncValue(async () =>
            await GetOrNullAsync<List<NotificationResponse>>(checkout.Notifications, $"/notifications/{id}") is { Count: > 0 } n ? n : null);
        before.Single().Recipient.ShouldBe(email);

        var atRest = string.Concat(
            await checkout.StoredTextAsync("orders", "SELECT customer_email, lines::text FROM orders"),
            await checkout.StoredTextAsync("orders", "SELECT payload FROM outbox"),
            await checkout.StoredTextAsync("notifications", "SELECT recipient, body FROM notifications"));
        var topic = checkout.ReadTopic(CheckoutTopics.Orders);

        atRest.ShouldContain("pii:v1:");
        atRest.ShouldNotContain(email);
        topic.ShouldNotBeEmpty();
        topic.ShouldAllBe(message => !message.Contains(email));
        topic.ShouldContain(message => message.Contains("pii:v1:"));

        (await checkout.Orders.DeleteAsync($"/customers/{customer}/personal-data")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await checkout.Orders.DeleteAsync($"/customers/{customer}/personal-data")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var after = (await GetOrNullAsync<List<NotificationResponse>>(checkout.Notifications, $"/notifications/{id}"))!.Single();
        after.Recipient.ShouldBe("[erased]");
        after.Kind.ShouldBe("order.completed");
        (await GetOrNullAsync<OrderResponse>(checkout.Orders, $"/orders/{id}"))!.Status.ShouldBe("Completed");
    }

    [RequiresCheckoutInfraFact]
    public async Task One_correlation_id_follows_an_order_through_every_service_and_every_kafka_hop()
    {
        await using var checkout = await CheckoutHarness.StartAsync();
        await checkout.SeedStockAsync("sku-corr", 5);

        var id = await checkout.PlaceOrderAsync("sku-corr", quantity: 1, unitPrice: 10m, correlationId: "corr-checkout-1");
        await checkout.OrderInAsync(id, "Completed");

        foreach (var service in new[] { "orders", "inventory", "payments", "invoices" })
        {
            var ids = await checkout.StoredTextAsync(service, "SELECT DISTINCT coalesce(correlation_id, '<none>') FROM outbox");
            ids.ShouldBe("corr-checkout-1|", $"{service} must stamp the id it received on everything it emits");
        }
    }
    [RequiresCheckoutInfraFact]
    public async Task One_trace_spans_every_kafka_hop_of_an_order_across_all_services()
    {
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == LabTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = span => { lock (spans) { spans.Add(span); } },
        };
        ActivitySource.AddActivityListener(listener);
        await using var checkout = await CheckoutHarness.StartAsync();
        await checkout.SeedStockAsync("sku-trace", 5);

        var id = await checkout.PlaceOrderAsync("sku-trace", quantity: 1, unitPrice: 10m, correlationId: "corr-trace-1");
        await checkout.OrderInAsync(id, "Completed");

        List<Activity> ofThisOrder;
        lock (spans)
        {
            ofThisOrder = spans.Where(a => a.GetTagItem("correlation_id") as string == "corr-trace-1").ToList();
        }

        ofThisOrder.Select(a => a.TraceId).Distinct().Count().ShouldBe(1, "every hop of one order belongs to one trace");
        var consumedTopics = ofThisOrder.Where(a => a.Kind == ActivityKind.Consumer).Select(a => a.GetTagItem("messaging.source.name")).Distinct().Count();
        consumedTopics.ShouldBeGreaterThanOrEqualTo(3, "inventory, payments and invoices each consume in the same trace");
        ofThisOrder.Where(a => a.Kind == ActivityKind.Producer).ShouldNotBeEmpty();
    }

    [RequiresCheckoutInfraFact]
    public async Task Every_checkout_service_can_be_called_from_the_browser_origin_of_the_front()
    {
        await using var checkout = await CheckoutHarness.StartAsync(antifraud: true);

        foreach (var (name, client) in new[]
        {
            ("orders", checkout.Orders), ("inventory", checkout.Inventory), ("payments", checkout.Payments),
            ("invoices", checkout.Invoices), ("notifications", checkout.Notifications), ("antifraud", checkout.Antifraud!),
        })
        {
            await FrontContract.AssertBrowserCanCallAsync(client, name);
        }
    }
}
