using System.Collections.Concurrent;
using Lab.Privacy;

namespace Lab.InMemory;

public sealed class InMemoryKeyStore : IKeyStore
{
    private readonly ConcurrentDictionary<Guid, byte[]> _keys = new();

    public Task<byte[]> GetOrCreateAsync(Guid subject, CancellationToken ct) =>
        Task.FromResult(_keys.GetOrAdd(subject, _ => AesGcmBox.NewKey()));

    public Task<byte[]?> FindAsync(Guid subject, CancellationToken ct) =>
        Task.FromResult(_keys.TryGetValue(subject, out var key) ? key : null);

    public Task<bool> DeleteAsync(Guid subject, CancellationToken ct) => Task.FromResult(_keys.TryRemove(subject, out _));
}
