using Lab.Messaging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Kafka;

/// <summary>Kafka behind the neutral broker interface. It keeps what it always did: an idempotent producer, a group per consumer and a dead-letter topic per topic.</summary>
public sealed class KafkaBroker(string bootstrapServers, ILoggerFactory? loggers = null, int? partitions = null) : IMessageBroker, IDisposable
{
    private readonly KafkaMessagePublisher _publisher = new(new KafkaOptions(bootstrapServers, string.Empty));

    public string Name => "Kafka";

    public BrokerCapabilities Capabilities { get; } = new(ScheduledDelivery: false, BrokerDeduplication: false, LockExpiryRedelivery: false);

    public Task EnsureAsync(BrokerTopology topology, CancellationToken ct) =>
        KafkaTopics.EnsureAsync(
            bootstrapServers,
            new KafkaTopicSettings(partitions ?? KafkaTopicSettings.FromEnvironment().Partitions, loggers?.CreateLogger<KafkaBroker>()),
            [.. topology.Destinations.Concat(topology.Subscriptions.Select(s => s.Destination)).Distinct(StringComparer.Ordinal).SelectMany(t => new[] { t, BrokerNames.DeadLetterOf(t) })]);

    public Task PublishAsync(OutboxMessage message, string destination, CancellationToken ct, string? error = null) =>
        _publisher.PublishAsync(message, destination, ct, error);

    public Task PublishAtAsync(OutboxMessage message, string destination, DateTimeOffset at, CancellationToken ct) =>
        throw new NotSupportedException("Kafka has no scheduled delivery. Hold the message in the outbox until it is due.");

    public IHostedService CreateConsumer(ConsumerOptions options, IMessageHandler handler) =>
        new KafkaConsumerHost(
            new KafkaConsumerOptions(bootstrapServers, options.Destinations, options.Group, options.MaxAttempts, options.Delay),
            handler, _publisher, loggers?.CreateLogger<KafkaConsumerHost>() ?? NullLogger<KafkaConsumerHost>.Instance);

    public void Dispose() => _publisher.Dispose();
}
