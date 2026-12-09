using System.Collections.Concurrent;
using Lab.Projections;

namespace Lab.InMemory;

public sealed class InMemoryCheckpointStore : ICheckpointStore
{
    private readonly ConcurrentDictionary<string, long> _positions = new();

    public Task<long?> GetAsync(string name, CancellationToken ct) =>
        Task.FromResult<long?>(_positions.TryGetValue(name, out var p) ? p : null);

    public Task SaveAsync(string name, long position, CancellationToken ct)
    {
        _positions[name] = position;
        return Task.CompletedTask;
    }

    public Task ResetAsync(string name, CancellationToken ct)
    {
        _positions.TryRemove(name, out _);
        return Task.CompletedTask;
    }
}
