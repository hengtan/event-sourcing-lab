using System.Collections.Concurrent;
using Lab.Kafka;
using Lab.SharedKernel;
using Lab.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Messaging.IntegrationTests;

public class KafkaConsumerLagTests : IAsyncLifetime
{
    private const string Bootstrap = RequiresInfraFactAttribute.KafkaBootstrap;

    private sealed class Gated : IMessageHandler
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<ConsumedMessage> Received { get; } = new();

        public void Release()
        {
            _gate.TrySetResult();
        }

        public async Task HandleAsync(ConsumedMessage message, CancellationToken ct)
        {
            await _gate.Task.WaitAsync(ct);
            Received.Enqueue(message);
        }
    }

    private readonly List<string> _topics = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_topics.Count > 0)
        {
            await KafkaTopics.DeleteAsync(Bootstrap, [.. _topics]);
        }
    }

    private async Task<string> NewTopicAsync()
    {
        var topic = "lab.test." + Guid.NewGuid().ToString("N")[..10];
        _topics.Add(topic);
        await KafkaTopics.EnsureAsync(Bootstrap, topic, topic + ".dlq");
        return topic;
    }

    private static string NewGroup() => "g-" + Guid.NewGuid().ToString("N")[..8];

    private static OutboxMessage Message(string key) => new(Guid.NewGuid(), "thing.happened.v1", "{}", key, DateTimeOffset.UtcNow);

    private static async Task<KafkaConsumerHost> StartAsync(string topic, string group, IMessageHandler handler, KafkaMessagePublisher publisher)
    {
        var options = new KafkaConsumerOptions(Bootstrap, [topic], group, 3, TimeSpan.FromMilliseconds(50), AllowAutoCreateTopics: false);
        var host = new KafkaConsumerHost(options, handler, publisher, NullLogger<KafkaConsumerHost>.Instance);
        await host.StartAsync(default);
        return host;
    }

    private static async Task PublishAsync(KafkaMessagePublisher publisher, string topic, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await publisher.PublishAsync(Message("key-" + i), topic, default);
        }
    }

    private static long TotalLag(string group, string topic)
    {
        using var reader = new KafkaLagReader(Bootstrap, group);
        return ReadWithRetry(reader, topic).Sum(p => p.Lag);
    }

    private static IReadOnlyList<PartitionLag> ReadWithRetry(KafkaLagReader reader, string topic)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return reader.Read([topic], TimeSpan.FromSeconds(10));
            }
            catch (Confluent.Kafka.KafkaException) when (attempt < 5)
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(500 * attempt));
            }
        }
    }

    [RequiresInfraFact(9092)]
    public async Task A_group_that_never_consumed_lags_by_everything_that_was_published()
    {
        var topic = await NewTopicAsync();
        using var publisher = new KafkaMessagePublisher(new KafkaOptions(Bootstrap, topic));

        await PublishAsync(publisher, topic, 9);

        using var reader = new KafkaLagReader(Bootstrap, NewGroup());
        await Eventually.Satisfies(() => Task.FromResult(ReadWithRetry(reader, topic).Sum(p => p.Lag)), lag => lag == 9);
        var partitions = ReadWithRetry(reader, topic);
        partitions.Sum(p => p.Lag).ShouldBe(9);
        partitions.All(p => p.Committed is null).ShouldBeTrue();
        partitions.Count.ShouldBeGreaterThan(1);
    }

    [RequiresInfraFact(9092)]
    public async Task With_the_consumer_paused_the_lag_is_exactly_what_was_produced_and_returns_to_zero_after_consuming()
    {
        const int produced = 12;
        var topic = await NewTopicAsync();
        var group = NewGroup();
        using var publisher = new KafkaMessagePublisher(new KafkaOptions(Bootstrap, topic));
        var warmup = new Gated();
        warmup.Release();
        var first = await StartAsync(topic, group, warmup, publisher);
        await PublishAsync(publisher, topic, 1);
        await Eventually.Satisfies(() => Task.FromResult(warmup.Received.Count), count => count == 1);
        await Eventually.Satisfies(() => Task.FromResult(TotalLag(group, topic)), lag => lag == 0);
        await first.StopAsync(default);

        await PublishAsync(publisher, topic, produced);

        using var reader = new KafkaLagReader(Bootstrap, group);
        var paused = ReadWithRetry(reader, topic);
        paused.Sum(p => p.Lag).ShouldBe(produced);
        paused.Count(p => p.Lag > 0).ShouldBeGreaterThan(1);
        using var metrics = new MetricRecorder();
        KafkaLagMonitor.Publish(group, paused);
        metrics.Gauge("lab.kafka.consumer_lag");
        metrics.Of("lab.kafka.consumer_lag", "group", group).Single(s => (string?)s.Tags["topic"] == topic).Value.ShouldBe(produced);

        var resumed = new Gated();
        resumed.Release();
        var second = await StartAsync(topic, group, resumed, publisher);
        await Eventually.Satisfies(() => Task.FromResult(resumed.Received.Count), count => count == produced);
        await Eventually.Satisfies(() => Task.FromResult(TotalLag(group, topic)), lag => lag == 0);
        KafkaLagMonitor.Publish(group, ReadWithRetry(reader, topic));
        metrics.Gauge("lab.kafka.consumer_lag");
        metrics.Of("lab.kafka.consumer_lag", "group", group).Last(s => (string?)s.Tags["topic"] == topic).Value.ShouldBe(0);
        await second.StopAsync(default);
        LabMetrics.ConsumerLagForgotten(group);
    }

    [RequiresInfraFact(9092)]
    public async Task The_running_consumer_exports_its_own_lag_while_a_slow_handler_holds_messages_and_drops_it_when_they_are_handled()
    {
        const int produced = 5;
        var previous = Environment.GetEnvironmentVariable(KafkaLagMonitor.IntervalEnvironmentVariable);
        Environment.SetEnvironmentVariable(KafkaLagMonitor.IntervalEnvironmentVariable, "1");
        try
        {
            var topic = await NewTopicAsync();
            var group = NewGroup();
            using var publisher = new KafkaMessagePublisher(new KafkaOptions(Bootstrap, topic));
            using var metrics = new MetricRecorder();
            var handler = new Gated();
            var host = await StartAsync(topic, group, handler, publisher);

            await PublishAsync(publisher, topic, produced);

            await Eventually.Satisfies(() => Task.FromResult(Observed(metrics, group, topic)), lag => lag == produced, TimeSpan.FromSeconds(30));
            handler.Release();
            await Eventually.Satisfies(() => Task.FromResult(handler.Received.Count), count => count == produced);
            await Eventually.Satisfies(() => Task.FromResult(Observed(metrics, group, topic)), lag => lag == 0, TimeSpan.FromSeconds(30));
            await host.StopAsync(default);
            var beforePoll = metrics.Of("lab.kafka.consumer_lag", "group", group).Count;
            Observed(metrics, group, topic);
            metrics.Of("lab.kafka.consumer_lag", "group", group).Count.ShouldBe(beforePoll);
        }
        finally
        {
            Environment.SetEnvironmentVariable(KafkaLagMonitor.IntervalEnvironmentVariable, previous);
        }
    }

    private static double? Observed(MetricRecorder metrics, string group, string topic)
    {
        try
        {
            metrics.Gauge("lab.kafka.consumer_lag");
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        return metrics.Of("lab.kafka.consumer_lag", "group", group).LastOrDefault(s => (string?)s.Tags["topic"] == topic)?.Value;
    }
}
