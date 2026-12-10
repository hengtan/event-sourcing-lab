using System.Collections.Concurrent;
using System.Diagnostics;
using Lab.Messaging;
using Lab.SharedKernel;
using Lab.TestSupport;
using Microsoft.Extensions.Hosting;

namespace Lab.Messaging.IntegrationTests;

/// <summary>
/// What every broker adapter promises, written once. Where brokers differ (scheduling, deduplication), the contract does not hide it:
/// it asserts the answer the adapter declares in its capabilities, so a broker that claims a feature must deliver it and one that does not must refuse.
/// </summary>
public static class BrokerContract
{
    private sealed class Probe(Func<ConsumedMessage, int, Task>? behave = null) : IMessageHandler
    {
        private readonly ConcurrentDictionary<Guid, int> _attempts = new();

        public ConcurrentQueue<ConsumedMessage> Handled { get; } = new();

        public ConcurrentQueue<(ConsumedMessage Message, int Attempt)> Tries { get; } = new();

        public ConcurrentQueue<Activity?> Spans { get; } = new();

        public async Task HandleAsync(ConsumedMessage message, CancellationToken ct)
        {
            var attempt = _attempts.AddOrUpdate(message.MessageId, 1, (_, n) => n + 1);
            Tries.Enqueue((message, attempt));
            if (behave is not null)
            {
                await behave(message, attempt);
            }

            Spans.Enqueue(Activity.Current);
            Handled.Enqueue(message);
        }
    }

    private static OutboxMessage Message(string payload = "{}", string key = "k", string? correlation = null, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), "thing.happened.v1", payload, key, DateTimeOffset.UtcNow, correlation);

    private static string NewGroup() => "g-" + Guid.NewGuid().ToString("N")[..8];

    private static async Task<IHostedService> StartAsync(IBrokerRig rig, string destination, string group, IMessageHandler handler, int maxAttempts = 3)
    {
        await rig.Broker.EnsureAsync(new BrokerTopology([destination], [new Subscription(destination, group, maxAttempts)]), default);
        var host = rig.Broker.CreateConsumer(new ConsumerOptions([destination], group, maxAttempts, TimeSpan.FromMilliseconds(50)), handler);
        await host.StartAsync(default);
        return host;
    }

    private static Task CountReaches<T>(ConcurrentQueue<T> queue, int count, TimeSpan? timeout = null) =>
        Eventually.Satisfies(() => Task.FromResult(queue.Count), n => n >= count, timeout);

    public static async Task Delivery_keeps_id_type_key_payload_and_correlation(IBrokerRig rig)
    {
        var destination = rig.NewDestination();
        var probe = new Probe();
        var host = await StartAsync(rig, destination, NewGroup(), probe);
        var sent = Message("""{"amount":10}""", "account-1", "corr-42");

        await rig.Broker.PublishAsync(sent, destination, default);

        await CountReaches(probe.Handled, 1);
        var got = probe.Handled.Single();
        Check(got.MessageId == sent.Id, "id");
        Check(got.Type == "thing.happened.v1", "type");
        Check(got.Key == "account-1", "key");
        Check(got.Payload == """{"amount":10}""", "payload");
        Check(got.CorrelationId == "corr-42", $"correlation id was '{got.CorrelationId}'");
        await host.StopAsync(default);
    }

    public static async Task A_failing_handler_is_retried_until_it_succeeds(IBrokerRig rig)
    {
        var destination = rig.NewDestination();
        var probe = new Probe((_, attempt) => attempt < 3 ? throw new InvalidOperationException("not yet") : Task.CompletedTask);
        var host = await StartAsync(rig, destination, NewGroup(), probe, maxAttempts: 5);

        await rig.Broker.PublishAsync(Message(), destination, default);

        await CountReaches(probe.Handled, 1);
        Check(probe.Tries.Count == 3, $"expected 3 tries, saw {probe.Tries.Count}");
        await host.StopAsync(default);
    }

    public static async Task A_poison_message_ends_in_the_dead_letter_destination_after_max_attempts(IBrokerRig rig)
    {
        var destination = rig.NewDestination();
        var dead = new Probe();
        var deadHost = await StartAsync(rig, BrokerNames.DeadLetterOf(destination), NewGroup(), dead);
        var poison = new Probe((_, _) => throw new InvalidOperationException("cannot process this"));
        var host = await StartAsync(rig, destination, NewGroup(), poison, maxAttempts: 3);
        var sent = Message("""{"bad":true}""");

        await rig.Broker.PublishAsync(sent, destination, default);

        await CountReaches(dead.Handled, 1);
        var got = dead.Handled.Single();
        Check(got.MessageId == sent.Id, "the dead letter keeps the message id");
        Check(got.Payload == sent.Payload, "the dead letter keeps the payload");
        Check(poison.Tries.Count == 3, $"expected exactly 3 deliveries before dead-lettering, saw {poison.Tries.Count}");
        Check(poison.Handled.IsEmpty, "a poison message is never counted as handled");
        await host.StopAsync(default);
        await deadHost.StopAsync(default);
    }

    public static async Task Every_group_gets_its_own_copy(IBrokerRig rig)
    {
        var destination = rig.NewDestination();
        var billing = new Probe();
        var shipping = new Probe();
        var hostA = await StartAsync(rig, destination, NewGroup(), billing);
        var hostB = await StartAsync(rig, destination, NewGroup(), shipping);

        await rig.Broker.PublishAsync(Message(), destination, default);

        await CountReaches(billing.Handled, 1);
        await CountReaches(shipping.Handled, 1);
        await hostA.StopAsync(default);
        await hostB.StopAsync(default);
    }

    public static async Task Messages_with_the_same_key_arrive_in_order(IBrokerRig rig)
    {
        var destination = rig.NewDestination();
        var probe = new Probe();
        var host = await StartAsync(rig, destination, NewGroup(), probe);

        for (var i = 0; i < 12; i++)
        {
            await rig.Broker.PublishAsync(Message($"{{\"n\":{i}}}", "same-key"), destination, default);
        }

        await CountReaches(probe.Handled, 12);
        Check(probe.Handled.Select(m => m.Payload).SequenceEqual(Enumerable.Range(0, 12).Select(i => $"{{\"n\":{i}}}")), "order broke within one key");
        await host.StopAsync(default);
    }

    public static async Task The_trace_of_the_publisher_continues_in_the_consumer(IBrokerRig rig)
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == LabTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        var destination = rig.NewDestination();
        var probe = new Probe();
        var host = await StartAsync(rig, destination, NewGroup(), probe);
        using var request = LabTelemetry.Source.StartActivity("request");

        await rig.Broker.PublishAsync(Message(), destination, default);

        await CountReaches(probe.Spans, 1);
        var consumed = probe.Spans.Single();
        Check(consumed is not null && consumed.TraceId == request!.TraceId, "the consumer span lost the trace id");
        Check(consumed!.Kind == ActivityKind.Consumer, "the consumer span is not a consumer span");
        await host.StopAsync(default);
    }

    public static async Task Scheduled_delivery_is_honoured_or_refused_as_declared(IBrokerRig rig)
    {
        var destination = rig.NewDestination();
        var probe = new Probe();
        var host = await StartAsync(rig, destination, NewGroup(), probe);
        var dueIn = TimeSpan.FromSeconds(2);

        if (!rig.Broker.Capabilities.ScheduledDelivery)
        {
            try
            {
                await rig.Broker.PublishAtAsync(Message(), destination, DateTimeOffset.UtcNow + dueIn, default);
                throw new InvalidOperationException($"{rig.Broker.Name} declares no scheduled delivery but accepted a scheduled message.");
            }
            catch (NotSupportedException)
            {
            }

            await host.StopAsync(default);
            return;
        }

        var publishedAt = DateTimeOffset.UtcNow;
        await rig.Broker.PublishAtAsync(Message(), destination, publishedAt + dueIn, default);
        await Task.Delay(TimeSpan.FromMilliseconds(700));
        Check(probe.Handled.IsEmpty, "a scheduled message arrived before its time");

        await CountReaches(probe.Handled, 1);
        Check(DateTimeOffset.UtcNow - publishedAt >= dueIn - TimeSpan.FromMilliseconds(100), "a scheduled message arrived early");
        await host.StopAsync(default);
    }

    public static async Task Duplicate_message_ids_are_dropped_or_delivered_as_declared(IBrokerRig rig)
    {
        var destination = rig.NewDestination();
        var probe = new Probe();
        var host = await StartAsync(rig, destination, NewGroup(), probe);
        var id = Guid.NewGuid();

        await rig.Broker.PublishAsync(Message(id: id), destination, default);
        await rig.Broker.PublishAsync(Message(id: id), destination, default);

        var expected = rig.Broker.Capabilities.BrokerDeduplication ? 1 : 2;
        await CountReaches(probe.Handled, expected);
        await Task.Delay(TimeSpan.FromMilliseconds(600));
        Check(probe.Handled.Count == expected, $"{rig.Broker.Name} declares dedup={rig.Broker.Capabilities.BrokerDeduplication} and delivered {probe.Handled.Count}, expected {expected}");
        await host.StopAsync(default);
    }

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Broker contract broken: " + what);
        }
    }
}
