namespace Lab.Messaging;

public static class MessageHeaders
{
    public const string MessageId = "message-id";
    public const string Type = "type";
    public const string Error = "error";
    public const string CorrelationId = "correlation-id";
    public const string TraceParent = "traceparent";
}

public sealed record ConsumedMessage(Guid MessageId, string Type, string? Key, string Payload, string Topic, string? CorrelationId = null);

public interface IMessageHandler
{
    Task HandleAsync(ConsumedMessage message, CancellationToken ct);
}

/// <summary>Makes any handler idempotent by message id. Delivery is at least once, so this is mandatory on every consumer.</summary>
public sealed class InboxMessageHandler(IInbox inbox, IMessageHandler inner, string consumer) : IMessageHandler
{
    public Task HandleAsync(ConsumedMessage message, CancellationToken ct) =>
        inbox.RunOnceAsync(message.MessageId, consumer, () => inner.HandleAsync(message, ct), ct);
}
