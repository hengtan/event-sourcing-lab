using Microsoft.Extensions.Hosting;

namespace Lab.Messaging;

/// <summary>What a broker does natively. A feature a broker lacks is not faked: asking for it fails loudly, and the contract tests assert each broker's own answer.</summary>
public sealed record BrokerCapabilities(bool ScheduledDelivery, bool BrokerDeduplication, bool LockExpiryRedelivery);

/// <param name="MaxAttempts">How many deliveries before the broker dead-letters the message. Brokers that count deliveries on their side need it when the subscription is created.</param>
public sealed record Subscription(string Destination, string Group, int MaxAttempts = 3);

/// <summary>Every destination also gets a dead-letter destination, named by <see cref="BrokerNames.DeadLetterOf"/>.</summary>
public sealed record BrokerTopology(IReadOnlyCollection<string> Destinations, IReadOnlyCollection<Subscription> Subscriptions);

/// <param name="MaxAttempts">How many times a message may fail before it is set aside in the dead-letter destination.</param>
public sealed record ConsumerOptions(IReadOnlyList<string> Destinations, string Group, int MaxAttempts = 3, TimeSpan? RetryDelay = null)
{
    public TimeSpan Delay => RetryDelay ?? TimeSpan.FromMilliseconds(200);
}

public static class BrokerNames
{
    public static string DeadLetterOf(string destination) => destination + ".dlq";
}

/// <summary>
/// The broker as the services see it: publish to a destination, consume as a group, and have a message that keeps failing end up in a dead-letter destination.
/// Delivery is at least once on every adapter, which is why every consumer sits behind an inbox.
/// </summary>
public interface IMessageBroker
{
    string Name { get; }

    BrokerCapabilities Capabilities { get; }

    Task EnsureAsync(BrokerTopology topology, CancellationToken ct);

    Task PublishAsync(OutboxMessage message, string destination, CancellationToken ct, string? error = null);

    /// <exception cref="NotSupportedException">The broker has no scheduled delivery. Check <see cref="Capabilities"/>.</exception>
    Task PublishAtAsync(OutboxMessage message, string destination, DateTimeOffset at, CancellationToken ct);

    IHostedService CreateConsumer(ConsumerOptions options, IMessageHandler handler);
}

public sealed class BrokerPublisher(IMessageBroker broker, string destination) : IMessagePublisher
{
    public Task PublishAsync(OutboxMessage message, CancellationToken ct) => broker.PublishAsync(message, destination, ct);
}
