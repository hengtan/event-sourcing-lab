using System.Diagnostics;
using System.Text;
using Confluent.Kafka;
using Lab.Messaging;
using Lab.SharedKernel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Kafka;

public sealed record KafkaConsumerOptions(
    string BootstrapServers, IReadOnlyList<string> Topics, string GroupId, int MaxAttempts = 3, TimeSpan? RetryDelay = null, bool AllowAutoCreateTopics = true)
{
    public KafkaConsumerOptions(string bootstrapServers, string topic, string groupId, int maxAttempts = 3, TimeSpan? retryDelay = null)
        : this(bootstrapServers, [topic], groupId, maxAttempts, retryDelay)
    {
    }

    public static string DeadLetterTopicFor(string topic) => BrokerNames.DeadLetterOf(topic);

    public TimeSpan Delay => RetryDelay ?? TimeSpan.FromMilliseconds(200);
}

/// <summary>
/// At-least-once consumer: the offset is committed only after the handler succeeds. A message that keeps failing
/// goes to the dead-letter topic so one poison message cannot block the partition.
/// </summary>
public sealed class KafkaConsumerHost(
    KafkaConsumerOptions options, IMessageHandler handler, KafkaMessagePublisher deadLetters, ILogger<KafkaConsumerHost> logger)
    : BackgroundService
{
    private readonly object _assignmentLock = new();
    private readonly HashSet<TopicPartition> _assigned = [];

    public IReadOnlyCollection<TopicPartition> Assignment
    {
        get
        {
            lock (_assignmentLock)
            {
                return [.. _assigned];
            }
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var consuming = Task.Factory.StartNew(() => Run(stoppingToken), stoppingToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        var lag = KafkaLagMonitor.FromEnvironment(options, logger);
        return lag is null ? consuming : Task.WhenAll(consuming, lag.RunAsync(stoppingToken));
    }

    private void Track(IEnumerable<TopicPartition> partitions, bool owned)
    {
        lock (_assignmentLock)
        {
            if (owned)
            {
                _assigned.UnionWith(partitions);
            }
            else
            {
                _assigned.ExceptWith(partitions);
            }
        }
    }

    private async Task Run(CancellationToken ct)
    {
        await BrokerEnsure.UntilAsync(
            _ => KafkaTopics.EnsureAsync(options.BootstrapServers, KafkaTopicSettings.FromEnvironment(logger), [.. options.Topics]),
            $"Ensuring the topics {string.Join(",", options.Topics)} before subscribing", logger, ct);
        if (ct.IsCancellationRequested)
        {
            return;
        }

        using var consumer = new ConsumerBuilder<string?, string>(new ConsumerConfig
        {
            BootstrapServers = options.BootstrapServers,
            GroupId = options.GroupId,
            EnableAutoCommit = false,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            AllowAutoCreateTopics = options.AllowAutoCreateTopics,
            TopicMetadataRefreshIntervalMs = 10_000,
        })
            .SetPartitionsAssignedHandler((_, partitions) =>
            {
                Track(partitions, owned: true);
                logger.LogInformation("Group {Group} assigned {Partitions}.", options.GroupId, string.Join(",", partitions.Select(p => $"{p.Topic}[{p.Partition.Value}]")));
            })
            .SetPartitionsRevokedHandler((_, partitions) => Track(partitions.Select(p => p.TopicPartition), owned: false))
            .SetPartitionsLostHandler((_, partitions) => Track(partitions.Select(p => p.TopicPartition), owned: false))
            .Build();
        consumer.Subscribe(options.Topics);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                ConsumeResult<string?, string>? result;
                try
                {
                    result = consumer.Consume(TimeSpan.FromMilliseconds(500));
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ConsumeException ex)
                {
                    logger.LogWarning(ex, "Kafka consume error on {Topics}; retrying.", string.Join(",", options.Topics));
                    await Task.Delay(options.Delay, CancellationToken.None);
                    continue;
                }

                if (result is null)
                {
                    continue;
                }

                await HandleWithRetryAsync(result, ct);
                Commit(consumer, result);
            }
        }
        finally
        {
            Close(consumer);
        }
    }

    private void Commit(IConsumer<string?, string> consumer, ConsumeResult<string?, string> result)
    {
        try
        {
            consumer.Commit(result);
        }
        catch (KafkaException ex)
        {
            logger.LogWarning(ex, "Offset commit for {Topic}[{Partition}]@{Offset} failed; the message will be delivered again.", result.Topic, result.Partition.Value, result.Offset.Value);
        }
    }

    private void Close(IConsumer<string?, string> consumer)
    {
        try
        {
            consumer.Close();
        }
        catch (KafkaException ex)
        {
            logger.LogWarning(ex, "Closing the consumer of group {Group} failed.", options.GroupId);
        }

        Track(Assignment, owned: false);
    }

    private async Task HandleWithRetryAsync(ConsumeResult<string?, string> result, CancellationToken ct)
    {
        var id = HeaderOf(result, MessageHeaders.MessageId);
        var type = HeaderOf(result, MessageHeaders.Type) ?? string.Empty;
        var correlation = HeaderOf(result, MessageHeaders.CorrelationId) ?? CorrelationContext.NewId();
        using var span = LabTelemetry.Start($"process {result.Topic}", ActivityKind.Consumer, HeaderOf(result, MessageHeaders.TraceParent));
        span?.SetTag("messaging.system", "kafka");
        span?.SetTag("messaging.source.name", result.Topic);
        span?.SetTag("messaging.message.type", type);
        span?.SetTag("correlation_id", correlation);
        var outbox = new OutboxMessage(
            Guid.TryParse(id, out var parsed) ? parsed : Guid.NewGuid(), type, result.Message.Value, result.Message.Key, DateTimeOffset.UtcNow, correlation);
        using var scope = CorrelationContext.Begin(correlation);
        using var logScope = logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlation });

        var handlingStarted = Stopwatch.GetTimestamp();
        string? lastError = Guid.TryParse(id, out _) ? null : $"missing or invalid {MessageHeaders.MessageId} header";
        for (var attempt = 1; lastError is null && attempt <= options.MaxAttempts; attempt++)
        {
            try
            {
                await handler.HandleAsync(new ConsumedMessage(outbox.Id, type, outbox.Key, outbox.Payload, result.Topic, correlation), ct);
                LabMetrics.MessageHandled(result.Topic, type, "ok", handlingStarted);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                span?.AddEvent(new ActivityEvent("handler.failed", tags: new ActivityTagsCollection { ["attempt"] = attempt }));
                logger.LogWarning(ex, "Handler failed for {MessageId}, attempt {Attempt}/{Max}.", outbox.Id, attempt, options.MaxAttempts);
                if (attempt == options.MaxAttempts)
                {
                    lastError = ex.Message;
                    break;
                }

                LabMetrics.MessageRetried(result.Topic);

                await Task.Delay(options.Delay * attempt, ct);
            }
        }

        var deadLetterTopic = KafkaConsumerOptions.DeadLetterTopicFor(result.Topic);
        span?.SetStatus(ActivityStatusCode.Error, lastError);
        LabMetrics.MessageHandled(result.Topic, type, "dead_lettered", handlingStarted);
        logger.LogError("Message {MessageId} sent to {Dlq}: {Error}", outbox.Id, deadLetterTopic, lastError);
        await deadLetters.PublishAsync(outbox, deadLetterTopic, CancellationToken.None, lastError);
    }

    private static string? HeaderOf(ConsumeResult<string?, string> result, string name) =>
        result.Message.Headers.TryGetLastBytes(name, out var bytes) ? Encoding.UTF8.GetString(bytes) : null;
}
