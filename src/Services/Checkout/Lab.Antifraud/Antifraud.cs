using Lab.Checkout.Contracts;
using Lab.Messaging;

namespace Lab.Antifraud;

public sealed record FraudFlag(Guid OrderId, string Reason, int Score);

public static class FraudRules
{
    public const decimal HighValue = 5_000m;
    public const int BulkQuantity = 10;
    public const int FlagFrom = 50;

    public static FraudFlag? Evaluate(OrderCreated order)
    {
        var reasons = new List<string>();
        var score = 0;
        if (order.Total >= HighValue)
        {
            score += 60;
            reasons.Add("high_value");
        }

        if (order.Lines.Any(l => l.Quantity >= BulkQuantity))
        {
            score += 30;
            reasons.Add("bulk_quantity");
        }

        return score >= FlagFrom ? new FraudFlag(order.OrderId, string.Join("+", reasons), score) : null;
    }
}

public interface IFraudFlagRepository
{
    Task AddAsync(FraudFlag flag, CancellationToken ct);

    Task<FraudFlag?> GetAsync(Guid orderId, CancellationToken ct);
}

/// <summary>
/// Added after the checkout was already running, without changing Orders, Inventory or Payments: it only listens to a topic that
/// already exists. That is the gain of choreography. It observes and flags; it does not block the flow.
/// </summary>
public sealed class ScoreOrderOnCreated(IFraudFlagRepository flags, IOutboxStore outbox, TimeProvider clock) : IEventConsumer<OrderCreated>
{
    public async Task HandleAsync(OrderCreated @event, ConsumedMessage message, CancellationToken ct)
    {
        if (FraudRules.Evaluate(@event) is not { } flag)
        {
            return;
        }

        await flags.AddAsync(flag, ct);
        await outbox.EmitAsync(
            clock, CheckoutEvents.FraudSuspected, new FraudSuspected(flag.OrderId, flag.Reason, flag.Score), flag.OrderId.ToString(), ct);
    }
}
