using System.Collections.Concurrent;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Lab.InMemory;
using Lab.Kafka;
using Lab.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Lab.Messaging.IntegrationTests;

public class KafkaPartitionTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string Bootstrap = RequiresInfraFactAttribute.KafkaBootstrap;
    private const int Partitions = 6;
    private readonly string _prefix = "lab.test.part." + Guid.NewGuid().ToString("N")[..8] + ".";
    private int _topics;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => KafkaTopics.DeleteByPrefixAsync(Bootstrap, _prefix);

    private string NewTopic() => _prefix + Interlocked.Increment(ref _topics);

    private static OutboxMessage Message(string key, int sequence) =>
        new(Guid.NewGuid(), "thing.happened.v1", sequence.ToString(), key, DateTimeOffset.UtcNow);

    private static string NewGroup() => "g-" + Guid.NewGuid().ToString("N")[..8];

    private static KafkaConsumerHost NewHost(string topic, string group, IMessageHandler handler, KafkaMessagePublisher dead) =>
        new(new KafkaConsumerOptions(Bootstrap, [topic], group, 3, TimeSpan.FromMilliseconds(50), AllowAutoCreateTopics: false),
            handler, dead, NullLogger<KafkaConsumerHost>.Instance);

    private static int PartitionCount(string topic)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = Bootstrap }).Build();
        return admin.GetMetadata(topic, TimeSpan.FromSeconds(10)).Topics.Single().Partitions.Count;
    }

    private sealed class PerKey : IMessageHandler
    {
        private readonly object _gate = new();
        public Dictionary<string, List<int>> Seen { get; } = [];

        public int Total
        {
            get
            {
                lock (_gate)
                {
                    return Seen.Values.Sum(v => v.Count);
                }
            }
        }

        public Task HandleAsync(ConsumedMessage message, CancellationToken ct)
        {
            lock (_gate)
            {
                if (!Seen.TryGetValue(message.Key!, out var list))
                {
                    Seen[message.Key!] = list = [];
                }

                list.Add(int.Parse(message.Payload));
            }

            return Task.CompletedTask;
        }
    }

    [Fact]
    public void The_partition_count_comes_from_the_setting_and_falls_back_to_six_when_it_is_missing_or_invalid()
    {
        KafkaTopicSettings.Resolve("12").ShouldBe(12);
        KafkaTopicSettings.Resolve(null).ShouldBe(6);
        KafkaTopicSettings.Resolve("0").ShouldBe(6);
        KafkaTopicSettings.Resolve("many").ShouldBe(6);
    }

    [RequiresInfraFact(9092)]
    public async Task A_new_topic_gets_the_configured_partitions_and_a_topic_with_fewer_is_raised_once_and_never_lowered()
    {
        var created = NewTopic();
        (await KafkaTopics.EnsureAsync(Bootstrap, new KafkaTopicSettings(4), created)).ShouldBeEmpty();
        PartitionCount(created).ShouldBe(4);

        var legacy = NewTopic();
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = Bootstrap }).Build())
        {
            await admin.CreateTopicsAsync([new TopicSpecification { Name = legacy, NumPartitions = 1, ReplicationFactor = 1 }]);
        }

        var first = await KafkaTopics.EnsureAsync(Bootstrap, new KafkaTopicSettings(Partitions), legacy);
        first.ShouldBe([new PartitionIncrease(legacy, 1, Partitions)]);
        (await KafkaTopics.EnsureAsync(Bootstrap, new KafkaTopicSettings(Partitions), legacy)).ShouldBeEmpty();
        (await KafkaTopics.EnsureAsync(Bootstrap, new KafkaTopicSettings(2), legacy)).ShouldBeEmpty();
        PartitionCount(legacy).ShouldBe(Partitions);
    }

    [RequiresInfraFact(9092)]
    public async Task Messages_of_one_key_stay_in_one_partition_and_are_consumed_in_publish_order_while_the_keys_spread_over_the_partitions()
    {
        const int aggregates = 12;
        const int events = 20;
        var topic = NewTopic();
        await KafkaTopics.EnsureAsync(Bootstrap, new KafkaTopicSettings(Partitions), topic, topic + ".dlq");
        using var publisher = new KafkaMessagePublisher(new KafkaOptions(Bootstrap, topic));
        var handler = new PerKey();
        var host = NewHost(topic, NewGroup(), handler, publisher);
        await host.StartAsync(default);

        var keys = Enumerable.Range(0, aggregates).Select(_ => Guid.NewGuid().ToString()).ToArray();
        for (var sequence = 0; sequence < events; sequence++)
        {
            foreach (var key in keys)
            {
                await publisher.PublishAsync(Message(key, sequence), default);
            }
        }

        await Eventually.Satisfies(() => Task.FromResult(handler.Total), total => total == aggregates * events, TimeSpan.FromSeconds(60));
        await host.StopAsync(default);

        foreach (var key in keys)
        {
            handler.Seen[key].ShouldBe(Enumerable.Range(0, events).ToList(), $"key {key} was consumed out of order");
        }

        var partitionsOfKey = ReadPartitionsOfKeys(topic, aggregates * events);
        partitionsOfKey.Keys.OrderBy(k => k).ShouldBe(keys.OrderBy(k => k));
        partitionsOfKey.Values.ShouldAllBe(p => p.Count == 1);
        var used = partitionsOfKey.Values.Select(p => p.Single()).Distinct().Order().ToList();
        used.Count.ShouldBeGreaterThan(1);
        output.WriteLine($"ordering: {aggregates} keys x {events} events, {used.Count}/{Partitions} partitions used ({string.Join(",", used)}), every key in exactly one partition, every key consumed in publish order");
    }

    private static Dictionary<string, HashSet<int>> ReadPartitionsOfKeys(string topic, int expected)
    {
        using var consumer = new ConsumerBuilder<string?, string>(new ConsumerConfig
        {
            BootstrapServers = Bootstrap,
            GroupId = NewGroup(),
            EnableAutoCommit = false,
            AutoOffsetReset = AutoOffsetReset.Earliest,
        }).Build();
        consumer.Assign(Enumerable.Range(0, Partitions).Select(p => new TopicPartitionOffset(topic, p, Offset.Beginning)));
        var partitions = new Dictionary<string, HashSet<int>>();
        var read = 0;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (read < expected && DateTime.UtcNow < deadline)
        {
            if (consumer.Consume(TimeSpan.FromMilliseconds(500)) is { } result)
            {
                read++;
                if (!partitions.TryGetValue(result.Message.Key!, out var set))
                {
                    partitions[result.Message.Key!] = set = [];
                }

                set.Add(result.Partition.Value);
            }
        }

        read.ShouldBe(expected);
        return partitions;
    }

    private sealed class Effects(string instance, ConcurrentDictionary<Guid, int> applied, ConcurrentDictionary<string, int> perInstance, ConcurrentQueue<(string Key, int Sequence)> order) : IMessageHandler
    {
        public Task HandleAsync(ConsumedMessage message, CancellationToken ct)
        {
            applied.AddOrUpdate(message.MessageId, 1, (_, n) => n + 1);
            perInstance.AddOrUpdate(instance, 1, (_, n) => n + 1);
            order.Enqueue((message.Key!, int.Parse(message.Payload)));
            return Task.CompletedTask;
        }
    }

    private sealed class Deliveries(IMessageHandler inner, ConcurrentDictionary<string, int> perInstance, string instance) : IMessageHandler
    {
        public Task HandleAsync(ConsumedMessage message, CancellationToken ct)
        {
            perInstance.AddOrUpdate(instance, 1, (_, n) => n + 1);
            return inner.HandleAsync(message, ct);
        }
    }

    [RequiresInfraFact(9092)]
    public async Task Two_consumers_of_one_group_split_the_partitions_and_the_survivor_takes_over_without_losing_or_repeating_an_effect()
    {
        const int aggregates = 24;
        const int perBatch = 5;
        var topic = NewTopic();
        await KafkaTopics.EnsureAsync(Bootstrap, new KafkaTopicSettings(Partitions), topic, topic + ".dlq");
        using var publisher = new KafkaMessagePublisher(new KafkaOptions(Bootstrap, topic));
        var group = NewGroup();
        var inbox = new InMemoryInbox();
        var applied = new ConcurrentDictionary<Guid, int>();
        var effectsBy = new ConcurrentDictionary<string, int>();
        var deliveriesBy = new ConcurrentDictionary<string, int>();
        var order = new ConcurrentQueue<(string Key, int Sequence)>();

        IMessageHandler Handler(string name) =>
            new Deliveries(new InboxMessageHandler(inbox, new Effects(name, applied, effectsBy, order), "scaling"), deliveriesBy, name);

        var first = NewHost(topic, group, Handler("A"), publisher);
        var second = NewHost(topic, group, Handler("B"), publisher);
        var all = Enumerable.Range(0, Partitions).Select(p => new TopicPartition(topic, p)).ToHashSet();

        await first.StartAsync(default);
        await Eventually.Satisfies(() => Task.FromResult(first.Assignment.Count), n => n == Partitions, TimeSpan.FromSeconds(30));

        await second.StartAsync(default);
        await Eventually.Satisfies(
            () => Task.FromResult((A: first.Assignment.ToHashSet(), B: second.Assignment.ToHashSet())),
            s => s.A.Count > 0 && s.B.Count > 0 && s.A.Count + s.B.Count == Partitions && !s.A.Overlaps(s.B),
            TimeSpan.FromSeconds(40));
        var splitA = first.Assignment.ToHashSet();
        var splitB = second.Assignment.ToHashSet();
        splitA.Overlaps(splitB).ShouldBeFalse();
        splitA.Union(splitB).ShouldBe(all, ignoreOrder: true);

        var keys = Enumerable.Range(0, aggregates).Select(_ => Guid.NewGuid().ToString()).ToArray();
        var sequence = 0;
        for (; sequence < perBatch; sequence++)
        {
            foreach (var key in keys)
            {
                await publisher.PublishAsync(Message(key, sequence), default);
            }
        }

        await Eventually.Satisfies(() => Task.FromResult(applied.Count), n => n == aggregates * perBatch, TimeSpan.FromSeconds(60));
        effectsBy.Keys.OrderBy(k => k).ShouldBe(["A", "B"]);
        var beforeFailover = effectsBy.ToDictionary(kv => kv.Key, kv => kv.Value);

        var publishing = Task.Run(async () =>
        {
            for (; sequence < perBatch * 2; sequence++)
            {
                foreach (var key in keys)
                {
                    await publisher.PublishAsync(Message(key, sequence), default);
                }
            }
        });
        await Task.Delay(300);
        await second.StopAsync(default);
        await publishing;

        await Eventually.Satisfies(() => Task.FromResult(first.Assignment.ToHashSet()), a => a.SetEquals(all), TimeSpan.FromSeconds(40));
        await Eventually.Satisfies(() => Task.FromResult(applied.Count), n => n == aggregates * perBatch * 2, TimeSpan.FromSeconds(60));
        await Task.Delay(TimeSpan.FromSeconds(2));
        await first.StopAsync(default);

        applied.Count.ShouldBe(aggregates * perBatch * 2);
        applied.Values.ShouldAllBe(n => n == 1);
        foreach (var key in keys)
        {
            order.Where(o => o.Key == key).Select(o => o.Sequence).ToList().ShouldBe(Enumerable.Range(0, perBatch * 2).ToList(), $"key {key} lost its order across the takeover");
        }

        var deliveries = deliveriesBy.Values.Sum();
        output.WriteLine($"scaling: {Partitions} partitions split A={string.Join(",", splitA.Select(p => p.Partition.Value).Order())} B={string.Join(",", splitB.Select(p => p.Partition.Value).Order())}");
        output.WriteLine($"scaling: before failover effects A={beforeFailover["A"]} B={beforeFailover["B"]}; after B stopped A owns all {Partitions}");
        output.WriteLine($"scaling: {aggregates * perBatch * 2} messages, {applied.Count} distinct effects, every effect applied once, {deliveries} handler deliveries ({deliveries - applied.Count} redelivered and deduplicated by the inbox)");
    }

    [RequiresInfraFact(9092)]
    public async Task The_offset_is_committed_only_after_the_handler_succeeds()
    {
        var topic = NewTopic();
        await KafkaTopics.EnsureAsync(Bootstrap, new KafkaTopicSettings(Partitions), topic, topic + ".dlq");
        using var publisher = new KafkaMessagePublisher(new KafkaOptions(Bootstrap, topic));
        var group = NewGroup();
        var entered = new TaskCompletionSource();
        var blocked = new Blocking(entered);
        var interrupted = NewHost(topic, group, blocked, publisher);
        await interrupted.StartAsync(default);

        var first = Message("account-1", 1);
        await publisher.PublishAsync(first, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await interrupted.StopAsync(default);

        var retry = new PerKey();
        var survivor = NewHost(topic, group, retry, publisher);
        await survivor.StartAsync(default);
        await Eventually.Satisfies(() => Task.FromResult(retry.Total), n => n == 1, TimeSpan.FromSeconds(40));
        await survivor.StopAsync(default);

        var afterSuccess = new PerKey();
        var next = NewHost(topic, group, afterSuccess, publisher);
        await next.StartAsync(default);
        await publisher.PublishAsync(Message("account-1", 2), default);
        await Eventually.Satisfies(() => Task.FromResult(afterSuccess.Total), n => n >= 1, TimeSpan.FromSeconds(40));
        await Task.Delay(TimeSpan.FromSeconds(2));
        await next.StopAsync(default);

        afterSuccess.Seen["account-1"].ShouldBe([2]);
    }

    private sealed class Blocking(TaskCompletionSource entered) : IMessageHandler
    {
        public async Task HandleAsync(ConsumedMessage message, CancellationToken ct)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
    }
}
