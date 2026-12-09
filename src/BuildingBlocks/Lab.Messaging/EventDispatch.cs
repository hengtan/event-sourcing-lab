using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Messaging;

public interface IEventConsumer<in TEvent>
{
    Task HandleAsync(TEvent @event, ConsumedMessage message, CancellationToken ct);
}

public static class EventJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web);
}

/// <summary>Routes a message to the handler registered for its type. A type nobody registered is not ours and is ignored.</summary>
public sealed class EventDispatcher(IServiceProvider services, IReadOnlyDictionary<string, EventDispatcherBuilder.Route> routes)
{
    public Task DispatchAsync(ConsumedMessage message, CancellationToken ct) =>
        routes.TryGetValue(message.Type, out var route) ? route(services, message, ct) : Task.CompletedTask;
}

public sealed class EventDispatcherBuilder
{
    public delegate Task Route(IServiceProvider services, ConsumedMessage message, CancellationToken ct);

    private readonly Dictionary<string, Route> _routes = [];
    private readonly HashSet<Type> _consumers = [];

    public IReadOnlyCollection<Type> ConsumerTypes => _consumers;

    public EventDispatcherBuilder On<TEvent, TConsumer>(string type) where TConsumer : class, IEventConsumer<TEvent>
    {
        _consumers.Add(typeof(TConsumer));
        _routes[type] = (services, message, ct) =>
        {
            var payload = JsonSerializer.Deserialize<TEvent>(message.Payload, EventJson.Options)
                ?? throw new InvalidOperationException($"Message {message.MessageId} of type {type} has an empty payload.");
            return services.GetRequiredService<TConsumer>().HandleAsync(payload, message, ct);
        };
        return this;
    }

    public EventDispatcher Build(IServiceProvider services) => new(services, _routes);
}

public static class OutboxEmitExtensions
{
    /// <summary>Stages an integration event in the current transaction. It is published only if the transaction commits.</summary>
    public static Task EmitAsync<TEvent>(
        this IOutboxStore outbox, TimeProvider clock, string type, TEvent payload, string key, CancellationToken ct) =>
        outbox.AddAsync(
            new OutboxMessage(
                Guid.NewGuid(), type, System.Text.Json.JsonSerializer.Serialize(payload, EventJson.Options), key, clock.GetUtcNow(),
                Lab.SharedKernel.CorrelationContext.Current), ct);
}
