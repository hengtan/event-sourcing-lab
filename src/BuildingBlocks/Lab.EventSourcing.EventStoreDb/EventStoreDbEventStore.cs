using EventStore.Client;

namespace Lab.EventSourcing.EventStoreDb;

public sealed class EventStoreDbEventStore(
    EventStoreClient client,
    EventTypeRegistry registry,
    EventSerializer serializer) : IEventStore
{
    private readonly StreamHeads _heads = new(client);

    public async Task<IReadOnlyList<StoredEvent>> ReadStreamAsync(StreamId stream, long fromRevision, CancellationToken ct)
    {
        var result = client.ReadStreamAsync(
            Direction.Forwards, stream.Value, StreamPosition.FromInt64(fromRevision), cancellationToken: ct);

        if (await result.ReadState == ReadState.StreamNotFound)
        {
            return [];
        }

        var events = new List<StoredEvent>();
        byte[]? head = null;
        await foreach (var resolved in result)
        {
            var e = resolved.Event;
            if (e.EventNumber == StreamPosition.Start)
            {
                head = e.Data.ToArray();
            }

            if (head is null && serializer.NeedsStreamHead(e.EventType))
            {
                head = await _heads.ReadAsync(stream.Value, ct);
            }

            events.Add(new StoredEvent(
                e.EventNumber.ToInt64(),
                serializer.Deserialize(e.EventType, e.Data.Span, head),
                EventSerializer.DeserializeMetadata(e.Metadata.Span)));
        }

        return events;
    }

    public async Task<StoredEvent?> ReadLastAsync(StreamId stream, CancellationToken ct)
    {
        var result = client.ReadStreamAsync(Direction.Backwards, stream.Value, StreamPosition.End, maxCount: 1, cancellationToken: ct);
        if (await result.ReadState == ReadState.StreamNotFound)
        {
            return null;
        }

        await foreach (var resolved in result)
        {
            var e = resolved.Event;
            var head = serializer.NeedsStreamHead(e.EventType) ? await _heads.ReadAsync(stream.Value, ct) : [];
            return new StoredEvent(
                e.EventNumber.ToInt64(),
                serializer.Deserialize(e.EventType, e.Data.Span, head),
                EventSerializer.DeserializeMetadata(e.Metadata.Span));
        }

        return null;
    }

    public async Task<long> AppendAsync(
        StreamId stream, ExpectedRevision expected, IReadOnlyList<NewEvent> events, CancellationToken ct)
    {
        var data = events
            .Select(e => new EventData(
                Uuid.FromGuid(e.Data.EventId),
                registry.NameOf(e.Data.GetType()),
                EventSerializer.Serialize(e.Data),
                EventSerializer.SerializeMetadata(e.Metadata)))
            .ToList();

        try
        {
            var result = expected.Kind switch
            {
                ExpectedRevisionKind.Any =>
                    await client.AppendToStreamAsync(stream.Value, StreamState.Any, data, cancellationToken: ct),
                ExpectedRevisionKind.NoStream =>
                    await client.AppendToStreamAsync(stream.Value, StreamState.NoStream, data, cancellationToken: ct),
                _ =>
                    await client.AppendToStreamAsync(stream.Value, StreamRevision.FromInt64(expected.Value), data, cancellationToken: ct),
            };

            return result.NextExpectedStreamRevision.ToInt64();
        }
        catch (WrongExpectedVersionException)
        {
            throw new ConcurrencyException(stream, expected);
        }
    }
}
