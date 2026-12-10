using Confluent.Kafka;
using Lab.SharedKernel;
using Microsoft.Extensions.Logging;

namespace Lab.Kafka;

public sealed record PartitionLag(string Group, string Topic, int Partition, long? Committed, long LowWatermark, long HighWatermark)
{
    public long Lag => ConsumerLag.For(Committed, LowWatermark, HighWatermark);
}

public static class ConsumerLag
{
    public static long For(long? committed, long lowWatermark, long highWatermark)
    {
        var next = committed is { } c and >= 0 ? Math.Max(c, lowWatermark) : lowWatermark;
        return Math.Max(0, highWatermark - next);
    }

    public static IReadOnlyDictionary<string, long> SumByTopic(IEnumerable<PartitionLag> partitions) =>
        partitions.GroupBy(p => p.Topic).ToDictionary(g => g.Key, g => g.Sum(p => p.Lag));
}

public sealed class KafkaLagReader : IDisposable
{
    private readonly string _group;
    private readonly IConsumer<Ignore, Ignore> _consumer;
    private readonly IAdminClient _admin;

    public KafkaLagReader(string bootstrapServers, string group)
    {
        _group = group;
        _consumer = new ConsumerBuilder<Ignore, Ignore>(new ConsumerConfig
        {
            BootstrapServers = bootstrapServers,
            GroupId = group,
            EnableAutoCommit = false,
            AllowAutoCreateTopics = false,
        }).Build();
        _admin = new DependentAdminClientBuilder(_consumer.Handle).Build();
    }

    public IReadOnlyList<PartitionLag> Read(IEnumerable<string> topics, TimeSpan timeout)
    {
        var partitions = new List<TopicPartition>();
        foreach (var topic in topics)
        {
            var metadata = _admin.GetMetadata(topic, timeout).Topics.FirstOrDefault(t => t.Topic == topic);
            if (metadata is null || metadata.Error.IsError)
            {
                continue;
            }

            partitions.AddRange(metadata.Partitions.Select(p => new TopicPartition(topic, p.PartitionId)));
        }

        if (partitions.Count == 0)
        {
            return [];
        }

        var committed = _consumer.Committed(partitions, timeout).ToDictionary(c => c.TopicPartition, c => c.Offset);
        return [.. partitions.Select(tp =>
        {
            var watermarks = _consumer.QueryWatermarkOffsets(tp, timeout);
            var offset = committed.GetValueOrDefault(tp, Offset.Unset);
            return new PartitionLag(_group, tp.Topic, tp.Partition.Value, offset.IsSpecial ? null : offset.Value, watermarks.Low.Value, watermarks.High.Value);
        })];
    }

    public void Dispose()
    {
        _admin.Dispose();
        _consumer.Dispose();
    }
}

public sealed class KafkaLagMonitor(string bootstrapServers, string group, IReadOnlyList<string> topics, TimeSpan interval, ILogger logger)
{
    public const string IntervalEnvironmentVariable = "KAFKA_LAG_INTERVAL_SECONDS";

    private static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan BrokerTimeout = TimeSpan.FromSeconds(5);

    public static TimeSpan? IntervalFromEnvironment() =>
        int.TryParse(Environment.GetEnvironmentVariable(IntervalEnvironmentVariable), out var seconds)
            ? seconds > 0 ? TimeSpan.FromSeconds(seconds) : null
            : DefaultInterval;

    public static KafkaLagMonitor? FromEnvironment(KafkaConsumerOptions options, ILogger logger) =>
        IntervalFromEnvironment() is { } interval ? new KafkaLagMonitor(options.BootstrapServers, options.GroupId, options.Topics, interval, logger) : null;

    public static void Publish(string group, IEnumerable<PartitionLag> partitions)
    {
        foreach (var (topic, lag) in ConsumerLag.SumByTopic(partitions))
        {
            LabMetrics.ConsumerLag(group, topic, lag);
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        KafkaLagReader? reader = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    reader ??= new KafkaLagReader(bootstrapServers, group);
                    Publish(group, reader.Read(topics, BrokerTimeout));
                }
                catch (Exception ex) when (ex is KafkaException or InvalidOperationException)
                {
                    logger.LogWarning(ex, "Reading the lag of group {Group} failed; the gauge is withdrawn until the broker answers.", group);
                    LabMetrics.ConsumerLagForgotten(group);
                    reader?.Dispose();
                    reader = null;
                }

                await Task.Delay(interval, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            reader?.Dispose();
            LabMetrics.ConsumerLagForgotten(group);
        }
    }
}
