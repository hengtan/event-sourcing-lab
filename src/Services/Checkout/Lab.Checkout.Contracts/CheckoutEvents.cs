namespace Lab.Checkout.Contracts;

public static class CheckoutTopics
{
    public const string Orders = "orders.events";
    public const string Inventory = "inventory.events";
    public const string Payments = "payments.events";
    public const string Invoices = "invoices.events";
    public const string Antifraud = "antifraud.events";
}

public static class CheckoutEvents
{
    public const string OrderCreated = "order.created.v1";
    public const string OrderCompleted = "order.completed.v1";
    public const string OrderCancelled = "order.cancelled.v1";
    public const string StockReserved = "stock.reserved.v1";
    public const string StockRejected = "stock.rejected.v1";
    public const string StockReleased = "stock.released.v1";
    public const string PaymentApproved = "payment.approved.v1";
    public const string PaymentDeclined = "payment.declined.v1";
    public const string InvoiceIssued = "invoice.issued.v1";
    public const string FraudSuspected = "fraud.suspected.v1";
}

public sealed record OrderLine(string Sku, int Quantity, decimal UnitPrice);

public sealed record OrderCreated(Guid OrderId, Guid CustomerId, string CustomerEmail, IReadOnlyList<OrderLine> Lines, decimal Total);

public sealed record OrderCompleted(Guid OrderId, Guid CustomerId, string CustomerEmail, string InvoiceNumber);

public sealed record OrderCancelled(Guid OrderId, Guid CustomerId, string CustomerEmail, string Reason);

/// <summary>Carries the total and the customer so Payments never has to ask Orders. Services share events, never databases or calls.</summary>
public sealed record StockReserved(Guid OrderId, Guid CustomerId, decimal Total);

public sealed record StockRejected(Guid OrderId, string Sku, string Reason);

public sealed record StockReleased(Guid OrderId);

public sealed record PaymentApproved(Guid OrderId, Guid PaymentId, decimal Amount);

public sealed record PaymentDeclined(Guid OrderId, string Reason);

public sealed record InvoiceIssued(Guid OrderId, string Number, decimal Amount);

public sealed record FraudSuspected(Guid OrderId, string Reason, int Score);
