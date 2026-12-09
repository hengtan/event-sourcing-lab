using Lab.Checkout.Contracts;
using Lab.Messaging;
using Lab.Privacy;

namespace Lab.Notifications;

public sealed record Notification(Guid Id, Guid OrderId, Guid CustomerId, string Kind, string Recipient, string Body);

public static class NotificationRecipients
{
    public const string Erased = "[erased]";
}

public interface INotificationRepository
{
    Task AddAsync(Notification notification, CancellationToken ct);

    Task<IReadOnlyList<Notification>> ListByOrderAsync(Guid orderId, CancellationToken ct);
}

/// <summary>Retryable and last in the chain: nothing depends on it, so it can fail and catch up without touching the order.</summary>
public sealed class NotifyOnOrderCompleted(INotificationRepository notifications, IPersonalDataProtector protector)
    : IEventConsumer<OrderCompleted>
{
    public async Task HandleAsync(OrderCompleted @event, ConsumedMessage message, CancellationToken ct)
    {
        if (await protector.RevealAsync(@event.CustomerId, @event.CustomerEmail, ct) is null)
        {
            return;
        }

        await notifications.AddAsync(
            new Notification(Guid.NewGuid(), @event.OrderId, @event.CustomerId, "order.completed", @event.CustomerEmail,
                $"Your order is confirmed. Invoice {@event.InvoiceNumber}."), ct);
    }
}

public sealed class NotifyOnOrderCancelled(INotificationRepository notifications, IPersonalDataProtector protector)
    : IEventConsumer<OrderCancelled>
{
    public async Task HandleAsync(OrderCancelled @event, ConsumedMessage message, CancellationToken ct)
    {
        if (await protector.RevealAsync(@event.CustomerId, @event.CustomerEmail, ct) is null)
        {
            return;
        }

        await notifications.AddAsync(
            new Notification(Guid.NewGuid(), @event.OrderId, @event.CustomerId, "order.cancelled", @event.CustomerEmail,
                $"Your order was cancelled ({@event.Reason}). Nothing was charged."), ct);
    }
}
