using Lab.Checkout.Contracts;
using Lab.Messaging;
using Lab.Orders;

namespace Lab.Checkout.Tests;

public sealed class OrderSagaOrderingTests
{
    private sealed class MemoryOrders : IOrderRepository
    {
        private readonly Dictionary<Guid, Order> _orders = [];

        public Task<bool> TryAddAsync(Order order, CancellationToken ct) => Task.FromResult(_orders.TryAdd(order.Id, order));

        public Task<Order?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(_orders.GetValueOrDefault(id));

        public Task<bool> TransitionAsync(Guid id, OrderStatus from, OrderStatus to, string? reason, CancellationToken ct)
        {
            if (!_orders.TryGetValue(id, out var order) || order.Status != from)
            {
                return Task.FromResult(false);
            }

            _orders[id] = order with { Status = to, Reason = reason ?? order.Reason };
            return Task.FromResult(true);
        }
    }

    private sealed class MemoryOutbox : IOutboxStore
    {
        public List<OutboxMessage> Messages { get; } = [];

        public Task AddAsync(OutboxMessage message, CancellationToken ct)
        {
            Messages.Add(message);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<OutboxMessage>> FetchPendingAsync(int batchSize, CancellationToken ct) => Task.FromResult<IReadOnlyList<OutboxMessage>>([]);

        public Task MarkPublishedAsync(Guid id, CancellationToken ct) => Task.CompletedTask;
    }

    private static readonly ConsumedMessage Envelope = new(Guid.NewGuid(), "x", null, "{}", "t");

    private static async Task<(MemoryOrders Orders, MemoryOutbox Outbox, Guid Id)> PendingOrderAsync()
    {
        var orders = new MemoryOrders();
        var id = Guid.NewGuid();
        await orders.TryAddAsync(new Order(id, Guid.NewGuid(), "a@b.co", 10m, OrderStatus.Pending, null, [new OrderLine("s", 1, 10m)]), default);
        return (orders, new MemoryOutbox(), id);
    }

    [Fact]
    public async Task The_invoice_arriving_before_the_payment_event_still_completes_the_order_and_the_late_payment_event_changes_nothing()
    {
        var (orders, outbox, id) = await PendingOrderAsync();

        await new CompleteOrderOnInvoiceIssued(orders, outbox, TimeProvider.System).HandleAsync(new InvoiceIssued(id, "NF-1", 10m), Envelope, default);
        await new MarkOrderPaid(orders).HandleAsync(new PaymentApproved(id, Guid.NewGuid(), 10m), Envelope, default);

        (await orders.GetAsync(id, default))!.Status.ShouldBe(OrderStatus.Completed);
        outbox.Messages.Count.ShouldBe(1);
    }

    [Fact]
    public async Task The_usual_order_payment_then_invoice_completes_once()
    {
        var (orders, outbox, id) = await PendingOrderAsync();
        var complete = new CompleteOrderOnInvoiceIssued(orders, outbox, TimeProvider.System);

        await new MarkOrderPaid(orders).HandleAsync(new PaymentApproved(id, Guid.NewGuid(), 10m), Envelope, default);
        await complete.HandleAsync(new InvoiceIssued(id, "NF-1", 10m), Envelope, default);
        await complete.HandleAsync(new InvoiceIssued(id, "NF-1", 10m), Envelope, default);

        (await orders.GetAsync(id, default))!.Status.ShouldBe(OrderStatus.Completed);
        outbox.Messages.Count.ShouldBe(1);
    }

    [Fact]
    public async Task An_invoice_never_completes_a_cancelled_order()
    {
        var (orders, outbox, id) = await PendingOrderAsync();
        await orders.TransitionAsync(id, OrderStatus.Pending, OrderStatus.Cancelled, "x", default);

        await new CompleteOrderOnInvoiceIssued(orders, outbox, TimeProvider.System).HandleAsync(new InvoiceIssued(id, "NF-1", 10m), Envelope, default);

        (await orders.GetAsync(id, default))!.Status.ShouldBe(OrderStatus.Cancelled);
        outbox.Messages.ShouldBeEmpty();
    }
}
