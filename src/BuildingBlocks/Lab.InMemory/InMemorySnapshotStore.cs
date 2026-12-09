using System.Collections.Concurrent;
using Lab.EventSourcing;

namespace Lab.InMemory;

public sealed class InMemorySnapshotStore : ISnapshotStore
{
    private readonly ConcurrentDictionary<StreamId, Snapshot> _snapshots = new();

    public Task<Snapshot?> LoadAsync(StreamId stream, CancellationToken ct) =>
        Task.FromResult(_snapshots.GetValueOrDefault(stream));

    public Task SaveAsync(Snapshot snapshot, CancellationToken ct)
    {
        _snapshots[snapshot.Stream] = snapshot;
        return Task.CompletedTask;
    }
}
