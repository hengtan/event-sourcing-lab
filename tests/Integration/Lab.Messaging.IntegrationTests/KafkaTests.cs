using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Confluent.Kafka;
using Lab.InMemory;
using Lab.Kafka;
using Lab.SharedKernel;
using Lab.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Messaging.IntegrationTests;

public class KafkaTests : IAsyncLifetime
{
    private const string Bootstrap = RequiresInfraFactAttribute.KafkaBootstrap;

    private sealed class Recording : IMessageHandler
    {
        public ConcurrentQueue<ConsumedMessage> Received { get; } = new();

        public Func<ConsumedMessage, bool> Poison { get; init; } = _ => false;

        public Task HandleAsync(ConsumedMessage message, CancellationToken ct)
        {
            if (Poison(message))
            {
                throw new InvalidOperationException("cannot process this message");
            }

            Received.Enqueue(message);
            return Task.CompletedTask;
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

    private string NewTopic()
    {
        var topic = "lab.test." + Guid.NewGuid().ToString("N")[..10];
        _topics.Add(topic);
        return topic;
    }

    private static OutboxMessage Message(string payload, string key = "k") =>
        new(Guid.NewGuid(), "thing.happened.v1", payload, key, DateTimeOffset.UtcNow);

    private static async Task<(KafkaConsumerHost Host, KafkaMessagePublisher Publisher)> StartAsync(
        string topic, IMessageHandler handler, int maxAttempts = 3)
    {
        await KafkaTopics.EnsureAsync(Bootstrap, topic, topic + ".dlq");
        var publisher = new KafkaMessagePublisher(new KafkaOptions(Bootstrap, topic));
        var options = new KafkaConsumerOptions(Bootstrap, [topic], "g-" + Guid.NewGuid().ToString("N")[..8], maxAttempts, TimeSpan.FromMilliseconds(50), AllowAutoCreateTopics: false);
        var host = new KafkaConsumerHost(options, handler, publisher, NullLogger<KafkaConsumerHost>.Instance);
        await host.StartAsync(default);
        return (host, publisher);
    }

    [RequiresInfraFact(9092)]
    public async Task A_published_message_reaches_the_consumer_with_its_id_type_key_and_payload()
    {
        var topic = NewTopic();
        var handler = new Recording();
        var (host, publisher) = await StartAsync(topic, handler);
        var message = Message("""{"amount":10}""", "account-1");

        await publisher.PublishAsync(message, default);

        var received = await Eventually.AsyncValue(() => Task.FromResult(handler.Received.TryPeek(out var m) ? m : null));
        received.MessageId.ShouldBe(message.Id);
        received.Type.ShouldBe("thing.happened.v1");
        received.Key.ShouldBe("account-1");
        received.Payload.ShouldBe("""{"amount":10}""");
        await host.StopAsync(default);
        publisher.Dispose();
    }

    private sealed class SpanRecording : IMessageHandler
    {
        public ConcurrentQueue<Activity> Seen { get; } = new();

        public Task HandleAsync(ConsumedMessage message, CancellationToken ct)
        {
            Seen.Enqueue(Activity.Current!);
            return Task.CompletedTask;
        }
    }

    [RequiresInfraFact(9092)]
    public async Task The_trace_started_by_the_request_continues_through_kafka_into_the_consumer()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == LabTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        var topic = NewTopic();
        var handler = new SpanRecording();
        var (host, publisher) = await StartAsync(topic, handler);
        using var request = LabTelemetry.Source.StartActivity("request");
        var staged = Message("traced");

        await publisher.PublishAsync(staged, default);

        var consumed = await Eventually.AsyncValue(() => Task.FromResult(handler.Seen.TryPeek(out var a) ? a : null));
        consumed.TraceId.ShouldBe(request!.TraceId);
        consumed.Kind.ShouldBe(ActivityKind.Consumer);
        consumed.OperationName.ShouldBe($"process {topic}");
        consumed.ParentSpanId.ShouldNotBe(request.SpanId);
        await host.StopAsync(default);
        publisher.Dispose();
    }

    [RequiresInfraFact(9092)]
    public async Task A_poison_message_is_counted_as_retried_then_dead_lettered()
    {
        using var metrics = new MetricRecorder();
        var topic = NewTopic();
        var (host, publisher) = await StartAsync(topic, new Recording { Poison = _ => true }, maxAttempts: 3);

        await publisher.PublishAsync(Message("poison"), default);

        await Eventually.AsyncValue(() => Task.FromResult(metrics.Sum("lab.messages.consumed", "topic", topic) > 0 ? "handled" : null));
        var outcomes = metrics.Of("lab.messages.consumed", "topic", topic);
        outcomes.Single().Tags["outcome"].ShouldBe("dead_lettered");
        metrics.Sum("lab.messages.retries", "topic", topic).ShouldBe(2);
        metrics.Of("lab.message.duration", "topic", topic).ShouldHaveSingleItem();
        await host.StopAsync(default);
        publisher.Dispose();
    }

    [RequiresInfraFact(9092)]
    public async Task A_message_delivered_twice_is_applied_once_when_the_handler_sits_behind_the_inbox()
    {
        var topic = NewTopic();
        var effects = new Recording();
        var (host, publisher) = await StartAsync(topic, new InboxMessageHandler(new InMemoryInbox(), effects, "balance-view"));
        var duplicated = Message("duplicated");
        var sentinel = Message("sentinel");

        await publisher.PublishAsync(duplicated, default);
        await publisher.PublishAsync(duplicated, default);
        await publisher.PublishAsync(sentinel, default);

        await Eventually.AsyncValue(() => Task.FromResult(effects.Received.Any(m => m.MessageId == sentinel.Id) ? effects : null));
        effects.Received.Count(m => m.MessageId == duplicated.Id).ShouldBe(1);
        await host.StopAsync(default);
        publisher.Dispose();
    }

    [RequiresInfraFact(9092)]
    public async Task A_poison_message_goes_to_the_dead_letter_topic_and_does_not_block_the_next_one()
    {
        var topic = NewTopic();
        var handler = new Recording { Poison = m => m.Payload == "poison" };
        var (host, publisher) = await StartAsync(topic, handler, maxAttempts: 2);
        var poison = Message("poison");
        var good = Message("good");

        await publisher.PublishAsync(poison, default);
        await publisher.PublishAsync(good, default);

        await Eventually.AsyncValue(() => Task.FromResult(handler.Received.Any(m => m.MessageId == good.Id) ? handler : null));
        handler.Received.Any(m => m.MessageId == poison.Id).ShouldBeFalse();

        using var dlq = new ConsumerBuilder<string?, string>(new ConsumerConfig
        {
            BootstrapServers = Bootstrap,
            GroupId = "dlq-" + Guid.NewGuid().ToString("N")[..8],
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
        }).Build();
        dlq.Subscribe(topic + ".dlq");
        var dead = dlq.Consume(TimeSpan.FromSeconds(20));

        dead.ShouldNotBeNull();
        dead.Message.Value.ShouldBe("poison");
        Encoding.UTF8.GetString(dead.Message.Headers.GetLastBytes(MessageHeaders.Error)).ShouldContain("cannot process");
        Encoding.UTF8.GetString(dead.Message.Headers.GetLastBytes(MessageHeaders.MessageId)).ShouldBe(poison.Id.ToString());
        await host.StopAsync(default);
        publisher.Dispose();
    }
}
