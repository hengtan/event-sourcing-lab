using Lab.Checkout.Contracts;
using Lab.Messaging;

namespace Lab.Notifications;

public sealed record Notification(Guid Id, Guid OrderId, string Kind, string Recipient, string Body);

public interface INotificationRepository
{
    Task AddAsync(Notification notification, CancellationToken ct);

    Task<IReadOnlyList<Notification>> ListByOrderAsync(Guid orderId, CancellationToken ct);
}

/// <summary>Retryable and last in the chain: nothing depends on it, so it can fail and catch up without touching the order.</summary>
public sealed class NotifyOnOrderCompleted(INotificationRepository notifications) : IEventConsumer<OrderCompleted>
{
    public Task HandleAsync(OrderCompleted @event, ConsumedMessage message, CancellationToken ct) =>
        notifications.AddAsync(
            new Notification(Guid.NewGuid(), @event.OrderId, "order.completed", @event.CustomerEmail,
                $"Your order is confirmed. Invoice {@event.InvoiceNumber}."), ct);
}

public sealed class NotifyOnOrderCancelled(INotificationRepository notifications) : IEventConsumer<OrderCancelled>
{
    public Task HandleAsync(OrderCancelled @event, ConsumedMessage message, CancellationToken ct) =>
        notifications.AddAsync(
            new Notification(Guid.NewGuid(), @event.OrderId, "order.cancelled", @event.CustomerEmail,
                $"Your order was cancelled ({@event.Reason}). Nothing was charged."), ct);
}
