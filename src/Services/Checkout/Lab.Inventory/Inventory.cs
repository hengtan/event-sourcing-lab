using Lab.Checkout.Contracts;
using Lab.Messaging;

namespace Lab.Inventory;

public static class StockPolicy
{
    public const string OutOfStock = "out_of_stock";

    public sealed record Shortage(string Sku);

    /// <summary>All or nothing: one missing unit rejects the whole order, so a half-reserved order can never exist.</summary>
    public static Shortage? FindShortage(IReadOnlyDictionary<string, int> available, IReadOnlyList<OrderLine> lines)
    {
        foreach (var sku in lines.GroupBy(l => l.Sku))
        {
            var needed = sku.Sum(l => l.Quantity);
            if (!available.TryGetValue(sku.Key, out var have) || have < needed)
            {
                return new Shortage(sku.Key);
            }
        }

        return null;
    }
}

public interface IStockRepository
{
    /// <summary>Reads the availability and locks the rows, so two orders for the last unit cannot both win.</summary>
    Task<IReadOnlyDictionary<string, int>> LockAsync(IReadOnlyCollection<string> skus, CancellationToken ct);

    Task ReserveAsync(Guid orderId, IReadOnlyList<OrderLine> lines, CancellationToken ct);

    /// <summary>Returns the units to stock. False when there was nothing reserved or it was already released.</summary>
    Task<bool> ReleaseAsync(Guid orderId, CancellationToken ct);

    Task SetAsync(string sku, int available, CancellationToken ct);

    Task<int?> GetAsync(string sku, CancellationToken ct);
}

public sealed class ReserveStockOnOrderCreated(IStockRepository stock, IOutboxStore outbox, TimeProvider clock) : IEventConsumer<OrderCreated>
{
    public async Task HandleAsync(OrderCreated @event, ConsumedMessage message, CancellationToken ct)
    {
        var available = await stock.LockAsync([.. @event.Lines.Select(l => l.Sku).Distinct()], ct);
        if (StockPolicy.FindShortage(available, @event.Lines) is { } shortage)
        {
            await outbox.EmitAsync(
                clock, CheckoutEvents.StockRejected, new StockRejected(@event.OrderId, shortage.Sku, StockPolicy.OutOfStock),
                @event.OrderId.ToString(), ct);
            return;
        }

        await stock.ReserveAsync(@event.OrderId, @event.Lines, ct);
        await outbox.EmitAsync(
            clock, CheckoutEvents.StockReserved, new StockReserved(@event.OrderId, @event.CustomerId, @event.Total), @event.OrderId.ToString(), ct);
    }
}

/// <summary>The compensation of the reservation. It exists because payment can still say no after stock said yes.</summary>
public sealed class ReleaseStockOnPaymentDeclined(IStockRepository stock, IOutboxStore outbox, TimeProvider clock) : IEventConsumer<PaymentDeclined>
{
    public async Task HandleAsync(PaymentDeclined @event, ConsumedMessage message, CancellationToken ct)
    {
        if (await stock.ReleaseAsync(@event.OrderId, ct))
        {
            await outbox.EmitAsync(clock, CheckoutEvents.StockReleased, new StockReleased(@event.OrderId), @event.OrderId.ToString(), ct);
        }
    }
}
