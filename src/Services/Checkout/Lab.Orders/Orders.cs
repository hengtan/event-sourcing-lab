using Lab.Checkout.Contracts;
using Lab.Messaging;
using Lab.Privacy;
using Lab.SharedKernel;

namespace Lab.Orders;

public enum OrderStatus { Pending, Paid, Completed, Cancelled }

public sealed record Order(
    Guid Id, Guid CustomerId, string CustomerEmail, decimal Total, OrderStatus Status, string? Reason, IReadOnlyList<OrderLine> Lines);

public static class OrderRules
{
    public static Result<Order> Place(Guid id, PlaceOrderRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.CustomerEmail))
        {
            return Error.Validation("order.customer_email_required", "The customer e-mail is required.");
        }

        if (request.Lines.Count == 0)
        {
            return Error.Validation("order.empty", "An order needs at least one line.");
        }

        if (request.Lines.Any(l => string.IsNullOrWhiteSpace(l.Sku) || l.Quantity <= 0 || l.UnitPrice < 0))
        {
            return Error.Validation("order.invalid_line", "Every line needs a SKU, a positive quantity and a price.");
        }

        if (!EmailAddress.TryNormalize(request.CustomerEmail, out var email))
        {
            return Error.Validation("order.invalid_customer_email", "Send a valid customer e-mail address.");
        }

        var total = request.Lines.Sum(l => l.Quantity * l.UnitPrice);
        return new Order(id, request.CustomerId, email, total, OrderStatus.Pending, null, request.Lines);
    }
}

public interface IOrderRepository
{
    /// <summary>False when the order id already exists, which is how a retried request stays idempotent.</summary>
    Task<bool> TryAddAsync(Order order, CancellationToken ct);

    Task<Order?> GetAsync(Guid id, CancellationToken ct);

    /// <summary>Conditional move. Returns false when the order was not in the expected state, so a late or repeated event does nothing.</summary>
    Task<bool> TransitionAsync(Guid id, OrderStatus from, OrderStatus to, string? reason, CancellationToken ct);
}

public sealed class PlaceOrder(
    IOrderRepository orders, IOutboxStore outbox, IUnitOfWork unitOfWork, IPersonalDataProtector protector, TimeProvider clock)
{
    public async Task<Result<Order>> ExecuteAsync(Guid orderId, PlaceOrderRequest request, CancellationToken ct)
    {
        var placed = OrderRules.Place(orderId, request);
        if (placed.IsFailure)
        {
            return placed.Error;
        }

        LabTelemetry.Tags(("order.id", orderId.ToString()), ("order.total", (double)placed.Value.Total), ("order.lines", placed.Value.Lines.Count));
        var protectedEmail = await protector.ProtectAsync(request.CustomerId, request.CustomerEmail, ct);
        return await unitOfWork.ExecuteAsync<Result<Order>>(async token =>
        {
            var order = placed.Value with { CustomerEmail = protectedEmail };
            if (!await orders.TryAddAsync(order, token))
            {
                return await orders.GetAsync(orderId, token) ?? order;
            }

            await outbox.EmitAsync(
                clock, CheckoutEvents.OrderCreated,
                new OrderCreated(order.Id, order.CustomerId, order.CustomerEmail, order.Lines, order.Total), order.Id.ToString(), token);
            return order;
        }, ct);
    }
}

internal static class Cancellation
{
    public static async Task CancelAsync(
        IOrderRepository orders, IOutboxStore outbox, TimeProvider clock, Guid orderId, string reason, CancellationToken ct)
    {
        if (await orders.GetAsync(orderId, ct) is not { } order
            || !await orders.TransitionAsync(orderId, OrderStatus.Pending, OrderStatus.Cancelled, reason, ct))
        {
            return;
        }

        LabTelemetry.Tags(("order.id", orderId.ToString()), ("order.cancelled.reason", reason));
        await outbox.EmitAsync(
            clock, CheckoutEvents.OrderCancelled, new OrderCancelled(orderId, order.CustomerId, order.CustomerEmail, reason), orderId.ToString(), ct);
    }
}

/// <summary>Compensation for an out-of-stock order: nothing was charged, so cancelling is enough.</summary>
public sealed class CancelOrderOnStockRejected(IOrderRepository orders, IOutboxStore outbox, TimeProvider clock) : IEventConsumer<StockRejected>
{
    public Task HandleAsync(StockRejected @event, ConsumedMessage message, CancellationToken ct) =>
        Cancellation.CancelAsync(orders, outbox, clock, @event.OrderId, $"{@event.Reason}:{@event.Sku}", ct);
}

public sealed class CancelOrderOnPaymentDeclined(IOrderRepository orders, IOutboxStore outbox, TimeProvider clock) : IEventConsumer<PaymentDeclined>
{
    public Task HandleAsync(PaymentDeclined @event, ConsumedMessage message, CancellationToken ct) =>
        Cancellation.CancelAsync(orders, outbox, clock, @event.OrderId, $"payment_declined:{@event.Reason}", ct);
}

public sealed class MarkOrderPaid(IOrderRepository orders) : IEventConsumer<PaymentApproved>
{
    public async Task HandleAsync(PaymentApproved @event, ConsumedMessage message, CancellationToken ct) =>
        await orders.TransitionAsync(@event.OrderId, OrderStatus.Pending, OrderStatus.Paid, null, ct);
}

public sealed class CompleteOrderOnInvoiceIssued(IOrderRepository orders, IOutboxStore outbox, TimeProvider clock) : IEventConsumer<InvoiceIssued>
{
    public async Task HandleAsync(InvoiceIssued @event, ConsumedMessage message, CancellationToken ct)
    {
        if (await orders.GetAsync(@event.OrderId, ct) is not { } order
            || !(await orders.TransitionAsync(@event.OrderId, OrderStatus.Paid, OrderStatus.Completed, null, ct)
                || await orders.TransitionAsync(@event.OrderId, OrderStatus.Pending, OrderStatus.Completed, null, ct)))
        {
            return;
        }

        await outbox.EmitAsync(
            clock, CheckoutEvents.OrderCompleted,
            new OrderCompleted(order.Id, order.CustomerId, order.CustomerEmail, @event.Number), order.Id.ToString(), ct);
    }
}
