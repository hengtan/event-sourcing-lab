using System.Text;
using Confluent.Kafka;
using System.Diagnostics;
using Lab.Messaging;
using Lab.SharedKernel;

namespace Lab.Kafka;

public sealed record KafkaOptions(string BootstrapServers, string DefaultTopic);

/// <summary>Idempotent producer with acks=all: a retry inside the producer never duplicates and an ack means durably replicated.</summary>
public sealed class KafkaMessagePublisher : IMessagePublisher, IDisposable
{
    private readonly IProducer<string?, string> _producer;
    private readonly string _defaultTopic;
    private int _disposed;

    public KafkaMessagePublisher(KafkaOptions options)
    {
        _defaultTopic = options.DefaultTopic;
        _producer = new ProducerBuilder<string?, string>(new ProducerConfig
        {
            BootstrapServers = options.BootstrapServers,
            Acks = Acks.All,
            EnableIdempotence = true,
            MessageTimeoutMs = 15_000,
        }).Build();
    }

    public Task PublishAsync(OutboxMessage message, CancellationToken ct) => PublishAsync(message, _defaultTopic, ct);

    public async Task PublishAsync(OutboxMessage message, string topic, CancellationToken ct, string? error = null)
    {
        using var span = LabTelemetry.Start($"publish {topic}", ActivityKind.Producer, message.TraceParent);
        span?.SetTag("messaging.system", "kafka");
        span?.SetTag("messaging.destination.name", topic);
        span?.SetTag("messaging.message.type", message.Type);
        span?.SetTag("correlation_id", message.CorrelationId);

        var headers = new Headers
        {
            { MessageHeaders.MessageId, Encoding.UTF8.GetBytes(message.Id.ToString()) },
            { MessageHeaders.Type, Encoding.UTF8.GetBytes(message.Type) },
        };
        if (message.CorrelationId is not null)
        {
            headers.Add(MessageHeaders.CorrelationId, Encoding.UTF8.GetBytes(message.CorrelationId));
        }

        if ((span?.Id ?? message.TraceParent) is { } traceParent)
        {
            headers.Add(MessageHeaders.TraceParent, Encoding.UTF8.GetBytes(traceParent));
        }

        if (error is not null)
        {
            headers.Add(MessageHeaders.Error, Encoding.UTF8.GetBytes(error));
        }

        await _producer.ProduceAsync(topic, new Message<string?, string> { Key = message.Key, Value = message.Payload, Headers = headers }, ct);
    }

    /// <summary>The container disposes one instance once per registration it is exposed under, so this must be safe to repeat.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _producer.Flush(TimeSpan.FromSeconds(5));
        _producer.Dispose();
    }
}
