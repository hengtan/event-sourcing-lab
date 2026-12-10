using Lab.Checkout.Contracts;
using Lab.Messaging;
using Lab.SharedKernel;

namespace Lab.Payments;

public enum PaymentStatus { Approved, Declined }

public sealed record Payment(Guid Id, Guid OrderId, decimal Amount, PaymentStatus Status, string? Reason);

public sealed record GatewayResult(bool Approved, string? Reason);

public interface IPaymentGateway
{
    /// <summary>The order id is the idempotency key with the real gateway, so a retried charge never bills twice.</summary>
    Task<GatewayResult> ChargeAsync(Guid orderId, Guid customerId, decimal amount, CancellationToken ct);
}

/// <summary>Stand-in for a card network: declines anything above a limit.</summary>
public sealed class LimitPaymentGateway(decimal limit) : IPaymentGateway
{
    public Task<GatewayResult> ChargeAsync(Guid orderId, Guid customerId, decimal amount, CancellationToken ct) =>
        Task.FromResult(amount > limit ? new GatewayResult(false, "limit_exceeded") : new GatewayResult(true, null));
}

public interface IPaymentRepository
{
    Task<bool> TryAddAsync(Payment payment, CancellationToken ct);

    Task<Payment?> GetByOrderAsync(Guid orderId, CancellationToken ct);
}

/// <summary>
/// The pivot of the saga. Before it, every step can be undone. After an approved payment the order moves forward only:
/// invoice and notification are retried, never compensated.
/// </summary>
public sealed class ChargeOnStockReserved(IPaymentGateway gateway, IPaymentRepository payments, IOutboxStore outbox, TimeProvider clock)
    : IEventConsumer<StockReserved>
{
    public async Task HandleAsync(StockReserved @event, ConsumedMessage message, CancellationToken ct)
    {
        var result = await gateway.ChargeAsync(@event.OrderId, @event.CustomerId, @event.Total, ct);
        var payment = new Payment(
            Guid.NewGuid(), @event.OrderId, @event.Total, result.Approved ? PaymentStatus.Approved : PaymentStatus.Declined, result.Reason);
        LabTelemetry.Tags(
            ("order.id", @event.OrderId.ToString()), ("payment.status", payment.Status.ToString()),
            ("payment.amount", (double)payment.Amount), ("payment.reason", result.Reason));
        if (!await payments.TryAddAsync(payment, ct))
        {
            return;
        }

        if (result.Approved)
        {
            await outbox.EmitAsync(
                clock, CheckoutEvents.PaymentApproved, new PaymentApproved(@event.OrderId, payment.Id, payment.Amount), @event.OrderId.ToString(), ct);
        }
        else
        {
            await outbox.EmitAsync(
                clock, CheckoutEvents.PaymentDeclined, new PaymentDeclined(@event.OrderId, result.Reason ?? "declined"), @event.OrderId.ToString(), ct);
        }
    }
}
