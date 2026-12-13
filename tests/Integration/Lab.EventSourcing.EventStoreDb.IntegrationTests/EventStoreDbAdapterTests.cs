using EventStore.Client;
using Lab.EventSourcing;
using Lab.EventSourcing.EventStoreDb;
using Lab.TestSupport;

namespace Lab.EventSourcing.EventStoreDb.IntegrationTests;

[EventType("probe.pinged.v1")]
public sealed record Pinged(Guid EventId, DateTimeOffset OccurredAt, int Seq) : DomainEvent(EventId, OccurredAt);

[EventType("probe.ponged.v2")]
public sealed record Ponged(Guid EventId, DateTimeOffset OccurredAt, int Seq, string Origin) : DomainEvent(EventId, OccurredAt);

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

    [RequiresInfraFact(2113)]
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

    [RequiresInfraFact(2113)]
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

    [RequiresInfraFact(2113)]
    public async Task Reading_a_missing_stream_returns_empty()
    {
        (await NewStore().ReadStreamAsync(StreamId.For("probe", Guid.NewGuid()), 0, default)).ShouldBeEmpty();
    }

    [RequiresInfraFact(2113)]
    public async Task Reading_the_last_event_returns_the_newest_one_or_null_for_a_missing_stream()
    {
        var store = NewStore();
        var stream = StreamId.For("probe", Guid.NewGuid());
        await store.AppendAsync(stream, ExpectedRevision.NoStream, [Ping(1), Ping(2), Ping(3)], default);

        var last = await store.ReadLastAsync(stream, default);

        last!.Revision.ShouldBe(2);
        ((Pinged)last.Data).Seq.ShouldBe(3);
        last.Metadata.CorrelationId.ShouldBe("corr-1");
        (await store.ReadLastAsync(StreamId.For("probe", Guid.NewGuid()), default)).ShouldBeNull();
    }

    [RequiresInfraFact(2113)]
    public async Task An_event_written_as_v1_years_ago_is_read_as_v2_and_the_stored_bytes_stay_untouched()
    {
        var registry = new EventTypeRegistry([typeof(Pinged).Assembly]);
        var chain = new UpcasterChain(registry,
            [new DelegateEventUpcaster("probe.ponged.v1", "probe.ponged.v2", p => p["origin"] ??= "legacy")]);
        var client = new EventStoreClient(EventStoreClientSettings.Create("esdb://localhost:2113?tls=false"));
        var store = new EventStoreDbEventStore(client, registry, new EventSerializer(registry, chain));
        var stream = StreamId.For("probe", Guid.NewGuid());
        var oldBytes = System.Text.Encoding.UTF8.GetBytes(
            $$"""{"eventId":"{{Guid.NewGuid()}}","occurredAt":"2023-05-01T10:00:00+00:00","seq":7}""");
        await client.AppendToStreamAsync(stream.Value, StreamState.NoStream,
            [new EventData(Uuid.NewUuid(), "probe.ponged.v1", oldBytes)]);

        var read = (await store.ReadStreamAsync(stream, 0, default)).Single();
        var raw = await client.ReadStreamAsync(Direction.Forwards, stream.Value, StreamPosition.Start).FirstAsync();

        var ponged = read.Data.ShouldBeOfType<Ponged>();
        ponged.Seq.ShouldBe(7);
        ponged.Origin.ShouldBe("legacy");
        raw.Event.EventType.ShouldBe("probe.ponged.v1");
        raw.Event.Data.ToArray().ShouldBe(oldBytes);
    }
}
