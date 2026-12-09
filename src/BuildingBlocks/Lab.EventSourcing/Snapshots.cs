using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.EventSourcing;

public interface ISnapshotable<TState> where TState : class
{
    TState CaptureSnapshot();

    void RestoreSnapshot(TState state);
}

/// <summary>State of the stream up to and including <see cref="Revision"/>. Immutable events make it safe forever.</summary>
public sealed record Snapshot(StreamId Stream, long Revision, string State);

public interface ISnapshotStore
{
    Task<Snapshot?> LoadAsync(StreamId stream, CancellationToken ct);

    Task SaveAsync(Snapshot snapshot, CancellationToken ct);
}

/// <summary>Loads the latest snapshot plus the events after it. A failed snapshot write never fails the command.</summary>
public sealed class SnapshottingRepository<TAggregate, TId, TState>(
    IEventStore store,
    ISnapshotStore snapshots,
    string category,
    int every,
    ILogger? logger = null) : IAggregateRepository<TAggregate, TId>
    where TAggregate : AggregateRoot<TId>, ISnapshotable<TState>
    where TId : notnull
    where TState : class
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    public async Task<TAggregate?> LoadAsync(TId id, CancellationToken ct)
    {
        var stream = StreamId.For(category, id);
        var snapshot = await snapshots.LoadAsync(stream, ct);
        var aggregate = (TAggregate)Activator.CreateInstance(typeof(TAggregate), nonPublic: true)!;
        var from = 0L;

        if (snapshot is not null)
        {
            aggregate.RestoreSnapshot(JsonSerializer.Deserialize<TState>(snapshot.State, Json)!);
            aggregate.RestoreVersion(snapshot.Revision);
            from = snapshot.Revision + 1;
        }

        var events = await store.ReadStreamAsync(stream, from, ct);
        if (snapshot is null && events.Count == 0)
        {
            return null;
        }

        aggregate.LoadFromHistory(events.Select(e => e.Data));
        return aggregate;
    }

    public async Task SaveAsync(TAggregate aggregate, EventMetadata? metadata, CancellationToken ct)
    {
        if (aggregate.UncommittedEvents.Count == 0)
        {
            return;
        }

        var previousCount = aggregate.Version + 1;
        var expected = aggregate.Version < 0 ? ExpectedRevision.NoStream : ExpectedRevision.At(aggregate.Version);
        var meta = metadata ?? EventMetadata.Empty;
        var batch = aggregate.UncommittedEvents.Select(e => new NewEvent(e, meta)).ToList();
        var stream = StreamId.For(category, aggregate.Id);

        await store.AppendAsync(stream, expected, batch, ct);
        aggregate.MarkCommitted();

        if ((aggregate.Version + 1) / every > previousCount / every)
        {
            try
            {
                var state = JsonSerializer.Serialize(aggregate.CaptureSnapshot(), Json);
                await snapshots.SaveAsync(new Snapshot(stream, aggregate.Version, state), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Snapshot write failed for {Stream}; events are safe, will retry at the next boundary.", stream);
            }
        }
    }
}
