using EventStore.Client;
using Grpc.Core;
using Lab.SharedKernel;

namespace Lab.EventSourcing.EventStoreDb;

public sealed class EventStoreDbEventStore(
    EventStoreClient client,
    EventTypeRegistry registry,
    EventSerializer serializer) : IEventStore, IStreamCatalog
{
    private readonly StreamHeads _heads = new(client);

    public async Task<IReadOnlyList<StoredEvent>> ReadStreamAsync(StreamId stream, long fromRevision, CancellationToken ct)
    {
        try
        {
            return await ReadForwardAsync(stream, fromRevision, ct);
        }
        catch (RpcException e) when (StoreFaults.LeavesOutcomeUnknown(e, ct))
        {
            throw StoreFaults.ReadFailed(stream, e);
        }
    }

    public async Task<StoredEvent?> ReadLastAsync(StreamId stream, CancellationToken ct)
    {
        try
        {
            return await ReadNewestAsync(stream, ct);
        }
        catch (RpcException e) when (StoreFaults.LeavesOutcomeUnknown(e, ct))
        {
            throw StoreFaults.ReadFailed(stream, e);
        }
    }

    private async Task<IReadOnlyList<StoredEvent>> ReadForwardAsync(StreamId stream, long fromRevision, CancellationToken ct)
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

    private async Task<StoredEvent?> ReadNewestAsync(StreamId stream, CancellationToken ct)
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

    /// <summary>
    /// Reads $all filtered on the server by the stream prefix, so it needs no projection and sees a stream the moment it is written. Only the
    /// first event of each stream is decoded.
    /// </summary>
    public async Task<IReadOnlyList<StreamStart>> StartsAsync(string category, CancellationToken ct)
    {
        var starts = new List<StreamStart>();
        var read = client.ReadAllAsync(Direction.Forwards, Position.Start, StreamFilter.Prefix(category + "-"), cancellationToken: ct);
        await foreach (var resolved in read)
        {
            var e = resolved.Event;
            if (e.EventNumber != StreamPosition.Start)
            {
                continue;
            }

            starts.Add(new StreamStart(new StreamId(e.EventStreamId), serializer.Deserialize(e.EventType, e.Data.Span, e.Data.Span)));
        }

        return starts;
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
        catch (RpcException e) when (StoreFaults.LeavesOutcomeUnknown(e, ct))
        {
            throw new AppendOutcomeUnknownException(stream, expected, e);
        }
    }
}

/// <summary>
/// The gRPC failures after which the event store may already hold the request: a deadline that ran out, a connection that went away, a
/// keepalive ping the server stopped answering or a connection that broke under the call (both reported as Internal, the second with an
/// HttpRequestException or IOException underneath) and a call cancelled underneath a caller that was still waiting. Any other Internal is a
/// fault the store reported, not silence, and keeps its own exception, as does a call the caller cancelled itself.
/// For an append that means the outcome is unknown; for a read, only that the store did not answer.
/// </summary>
public static class StoreFaults
{
    public static bool LeavesOutcomeUnknown(RpcException e, CancellationToken ct) =>
        !ct.IsCancellationRequested && e.StatusCode switch
        {
            StatusCode.DeadlineExceeded or StatusCode.Unavailable or StatusCode.Cancelled => true,
            StatusCode.Internal => IsKeepAliveTimeout(e.Status.Detail) || IsBrokenTransport(e.Status),
            _ => false,
        };

    public static StoreUnavailableException ReadFailed(StreamId stream, RpcException e) =>
        new($"Reading stream '{stream}' did not finish: the event store stopped answering ({e.StatusCode}).", e);

    private static bool IsBrokenTransport(Status status) =>
        status.DebugException is HttpRequestException or IOException
        || status.DebugException?.InnerException is HttpRequestException or IOException;

    private static bool IsKeepAliveTimeout(string? detail) =>
        detail is not null
        && (detail.Contains("KeepAlive", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("didn't respond to a ping", StringComparison.OrdinalIgnoreCase));
}
