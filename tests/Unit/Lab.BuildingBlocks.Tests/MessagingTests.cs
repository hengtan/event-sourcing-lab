using Lab.InMemory;
using Lab.Messaging;

namespace Lab.BuildingBlocks.Tests;

public class MessagingTests
{
    private sealed class RecordingPublisher : IMessagePublisher
    {
        public List<Guid> Sent { get; } = [];
        public bool Fail { get; set; }

        public Task PublishAsync(OutboxMessage message, CancellationToken ct)
        {
            if (Fail)
            {
                throw new InvalidOperationException("broker down");
            }

            Sent.Add(message.Id);
            return Task.CompletedTask;
        }
    }

    private static OutboxMessage Msg(DateTimeOffset at) => new(Guid.NewGuid(), "t", "{}", null, at);

    [Fact]
    public async Task Relay_publishes_pending_messages_once_and_marks_them()
    {
        var store = new InMemoryOutboxStore();
        var publisher = new RecordingPublisher();
        var relay = new OutboxProcessor(store, publisher);
        await store.AddAsync(Msg(DateTimeOffset.UtcNow), CancellationToken.None);
        await store.AddAsync(Msg(DateTimeOffset.UtcNow), CancellationToken.None);

        (await relay.ProcessBatchAsync(10, CancellationToken.None)).ShouldBe(2);
        (await relay.ProcessBatchAsync(10, CancellationToken.None)).ShouldBe(0);
        publisher.Sent.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Broker_failure_keeps_the_message_pending_for_the_next_run()
    {
        var store = new InMemoryOutboxStore();
        var publisher = new RecordingPublisher { Fail = true };
        var relay = new OutboxProcessor(store, publisher);
        await store.AddAsync(Msg(DateTimeOffset.UtcNow), CancellationToken.None);

        await Should.ThrowAsync<InvalidOperationException>(() => relay.ProcessBatchAsync(10, CancellationToken.None));
        publisher.Fail = false;

        (await relay.ProcessBatchAsync(10, CancellationToken.None)).ShouldBe(1);
    }

    [Fact]
    public async Task Inbox_runs_the_side_effect_once_per_consumer()
    {
        var inbox = new InMemoryInbox();
        var id = Guid.NewGuid();
        var runs = 0;

        await inbox.RunOnceAsync(id, "projection", () => { runs++; return Task.CompletedTask; }, CancellationToken.None);
        await inbox.RunOnceAsync(id, "projection", () => { runs++; return Task.CompletedTask; }, CancellationToken.None);
        await inbox.RunOnceAsync(id, "other-consumer", () => { runs++; return Task.CompletedTask; }, CancellationToken.None);

        runs.ShouldBe(2);
    }
}
