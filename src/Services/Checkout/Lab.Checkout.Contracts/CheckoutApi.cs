namespace Lab.Checkout.Contracts;

public sealed record PlaceOrderRequest(Guid CustomerId, string CustomerEmail, IReadOnlyList<OrderLine> Lines);

public sealed record OrderResponse(Guid OrderId, string Status, string? Reason, decimal Total);

/// <summary>The stock to set. <c>available</c> is required on the wire: a body without it is a 400, never a silent reset to zero.</summary>
public sealed record SetStockRequest([property: System.Text.Json.Serialization.JsonRequired] int Available);

public sealed record StockResponse(string Sku, int Available);

public sealed record PaymentResponse(Guid OrderId, Guid PaymentId, string Status, string? Reason, decimal Amount);

public sealed record InvoiceResponse(Guid OrderId, string Number, decimal Amount);

public sealed record NotificationResponse(Guid OrderId, string Kind, string Recipient, string Body);

public sealed record FraudFlagResponse(Guid OrderId, string Reason, int Score);
