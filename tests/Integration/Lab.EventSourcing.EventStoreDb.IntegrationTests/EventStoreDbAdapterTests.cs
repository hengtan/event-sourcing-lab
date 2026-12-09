using System.Net.Sockets;
using EventStore.Client;
using Lab.EventSourcing;
using Lab.EventSourcing.EventStoreDb;

namespace Lab.EventSourcing.EventStoreDb.IntegrationTests;

[EventType("probe.pinged.v1")]
public sealed record Pinged(Guid EventId, DateTimeOffset OccurredAt, int Seq) : DomainEvent(EventId, OccurredAt);

/// <summary>Skipped unless `make up` is running EventStoreDB on localhost:2113.</summary>
public sealed class RequiresEventStoreFactAttribute : FactAttribute
{
    public RequiresEventStoreFactAttribute()
    {
        try
        {
            using var tcp = new TcpClient();
            tcp.ConnectAsync("localhost", 2113).Wait(TimeSpan.FromMilliseconds(500));
            if (!tcp.Connected)
            {
                Skip = "EventStoreDB is not running on localhost:2113 (run `make up`).";
            }
        }
        catch (Exception)
        {
            Skip = "EventStoreDB is not running on localhost:2113 (run `make up`).";
        }
    }
}

public class EventStoreDbAdapterTests
{
    private static EventStoreDbEventStore NewStore()
    {
        var registry = new EventTypeRegistry([typeof(Pinged).Assembly]);
        var client = new EventStoreClient(EventStoreClientSettings.Create("esdb://localhost:2113?tls=false"));
        return new EventStoreDbEventStore(client, registry, new EventSerializer(registry));
    }

    private static NewEvent Ping(int seq) =>
        new(new Pinged(Guid.NewGuid(), DateTimeOffset.UtcNow, seq), new EventMetadata("corr-1"));

    [RequiresEventStoreFact]
    public async Task Append_and_read_round_trip_with_metadata()
    {
        var store = NewStore();
        var stream = StreamId.For("probe", Guid.NewGuid());

        var last = await store.AppendAsync(stream, ExpectedRevision.NoStream, [Ping(1), Ping(2)], default);
        var events = await store.ReadStreamAsync(stream, 0, default);

        last.ShouldBe(1);
        events.Count.ShouldBe(2);
        events[1].Revision.ShouldBe(1);
        events[0].Metadata.CorrelationId.ShouldBe("corr-1");
        ((Pinged)events[1].Data).Seq.ShouldBe(2);
    }

    [RequiresEventStoreFact]
    public async Task Wrong_expected_revision_throws_concurrency_exception()
    {
        var store = NewStore();
        var stream = StreamId.For("probe", Guid.NewGuid());
        await store.AppendAsync(stream, ExpectedRevision.NoStream, [Ping(1)], default);

        await Should.ThrowAsync<ConcurrencyException>(
            () => store.AppendAsync(stream, ExpectedRevision.NoStream, [Ping(2)], default));
        await Should.ThrowAsync<ConcurrencyException>(
            () => store.AppendAsync(stream, ExpectedRevision.At(5), [Ping(2)], default));
    }

    [RequiresEventStoreFact]
    public async Task Reading_a_missing_stream_returns_empty()
    {
        (await NewStore().ReadStreamAsync(StreamId.For("probe", Guid.NewGuid()), 0, default)).ShouldBeEmpty();
    }
}
