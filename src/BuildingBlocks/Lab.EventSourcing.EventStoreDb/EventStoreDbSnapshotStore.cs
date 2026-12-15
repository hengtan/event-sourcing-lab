using System.Text.Json;
using EventStore.Client;
using Grpc.Core;

namespace Lab.EventSourcing.EventStoreDb;

/// <summary>Snapshots live in a sibling stream (snapshot-account-123) of the same event store, as in the diagram.</summary>
public sealed class EventStoreDbSnapshotStore(EventStoreClient client) : ISnapshotStore
{
    private const string EventType = "snapshot.v1";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Payload(long Revision, string State);

    private static string NameOf(StreamId stream) => $"snapshot-{stream.Value}";

    public async Task<Snapshot?> LoadAsync(StreamId stream, CancellationToken ct)
    {
        try
        {
            return await ReadNewestAsync(stream, ct);
        }
        catch (RpcException e) when (StoreFaults.LeavesOutcomeUnknown(e, ct))
        {
            throw StoreFaults.ReadFailed(new StreamId(NameOf(stream)), e);
        }
    }

    private async Task<Snapshot?> ReadNewestAsync(StreamId stream, CancellationToken ct)
    {
        var result = client.ReadStreamAsync(Direction.Backwards, NameOf(stream), StreamPosition.End, maxCount: 1, cancellationToken: ct);
        if (await result.ReadState == ReadState.StreamNotFound)
        {
            return null;
        }

        await foreach (var resolved in result)
        {
            var payload = JsonSerializer.Deserialize<Payload>(resolved.Event.Data.Span, Json)!;
            return new Snapshot(stream, payload.Revision, payload.State);
        }

        return null;
    }

    public async Task SaveAsync(Snapshot snapshot, CancellationToken ct)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new Payload(snapshot.Revision, snapshot.State), Json);
        await client.AppendToStreamAsync(
            NameOf(snapshot.Stream), StreamState.Any, [new EventData(Uuid.NewUuid(), EventType, data)], cancellationToken: ct);
    }
}
