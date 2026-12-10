using Lab.Checkout.Contracts;
using Lab.Messaging;
using Lab.SharedKernel;

namespace Lab.Invoices;

public sealed record Invoice(Guid OrderId, string Number, decimal Amount);

public interface IInvoiceIssuer
{
    /// <summary>The tax authority. It can be down, which is why this step is retried instead of ever cancelling a paid order.</summary>
    Task<string> IssueAsync(Guid orderId, decimal amount, CancellationToken ct);
}

public sealed class SequentialInvoiceIssuer : IInvoiceIssuer
{
    public Task<string> IssueAsync(Guid orderId, decimal amount, CancellationToken ct) =>
        Task.FromResult("NF-" + orderId.ToString("N")[..8].ToUpperInvariant());
}

public interface IInvoiceRepository
{
    Task<bool> TryAddAsync(Invoice invoice, CancellationToken ct);

    Task<Invoice?> GetByOrderAsync(Guid orderId, CancellationToken ct);
}

/// <summary>Retryable step. If the issuer throws, the transaction rolls back, the consumer retries, then the message goes to the dead letter topic.</summary>
public sealed class IssueInvoiceOnPaymentApproved(IInvoiceIssuer issuer, IInvoiceRepository invoices, IOutboxStore outbox, TimeProvider clock)
    : IEventConsumer<PaymentApproved>
{
    public async Task HandleAsync(PaymentApproved @event, ConsumedMessage message, CancellationToken ct)
    {
        var number = await issuer.IssueAsync(@event.OrderId, @event.Amount, ct);
        LabTelemetry.Tags(("order.id", @event.OrderId.ToString()), ("invoice.number", number), ("invoice.amount", (double)@event.Amount));
        if (!await invoices.TryAddAsync(new Invoice(@event.OrderId, number, @event.Amount), ct))
        {
            return;
        }

        await outbox.EmitAsync(
            clock, CheckoutEvents.InvoiceIssued, new InvoiceIssued(@event.OrderId, number, @event.Amount), @event.OrderId.ToString(), ct);
    }
}
