using System.Collections.Concurrent;

namespace Lab.Bff;

public sealed class SessionStoreUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public interface ISessionStore
{
    Task CreateAsync(SessionRecord record, TimeSpan timeToLive, CancellationToken ct);

    Task<SessionRecord?> GetAsync(string id, CancellationToken ct);

    Task<bool> ReplaceAsync(SessionRecord next, long expectedVersion, TimeSpan timeToLive, CancellationToken ct);

    Task<bool> TouchAsync(string id, DateTimeOffset seenAt, TimeSpan timeToLive, CancellationToken ct);

    Task DeleteAsync(string id, CancellationToken ct);

    Task<IAsyncDisposable?> TryLockAsync(string id, TimeSpan lease, CancellationToken ct);
}

public sealed class InMemorySessionStore(SessionCodec codec, TimeProvider clock) : ISessionStore
{
    private sealed record Entry(StoredSession Data, DateTimeOffset Expires);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public int Count => _entries.Count;

    public IReadOnlyCollection<string> RawPayloads => [.. _entries.Values.SelectMany(e => new[] { e.Data.Open, e.Data.Sealed })];

    public Task CreateAsync(SessionRecord record, TimeSpan timeToLive, CancellationToken ct)
    {
        _entries[record.Id] = new Entry(codec.Encode(record), clock.GetUtcNow() + timeToLive);
        return Task.CompletedTask;
    }

    public Task<SessionRecord?> GetAsync(string id, CancellationToken ct)
    {
        if (!_entries.TryGetValue(id, out var entry))
        {
            return Task.FromResult<SessionRecord?>(null);
        }

        if (entry.Expires <= clock.GetUtcNow())
        {
            _entries.TryRemove(new KeyValuePair<string, Entry>(id, entry));
            return Task.FromResult<SessionRecord?>(null);
        }

        return Task.FromResult(codec.Decode(id, entry.Data));
    }

    public Task<bool> ReplaceAsync(SessionRecord next, long expectedVersion, TimeSpan timeToLive, CancellationToken ct)
    {
        while (true)
        {
            if (!_entries.TryGetValue(next.Id, out var current) || current.Data.Version != expectedVersion || current.Expires <= clock.GetUtcNow())
            {
                return Task.FromResult(false);
            }

            if (_entries.TryUpdate(next.Id, new Entry(codec.Encode(next), clock.GetUtcNow() + timeToLive), current))
            {
                return Task.FromResult(true);
            }
        }
    }

    public Task<bool> TouchAsync(string id, DateTimeOffset seenAt, TimeSpan timeToLive, CancellationToken ct)
    {
        while (true)
        {
            if (!_entries.TryGetValue(id, out var current) || current.Expires <= clock.GetUtcNow())
            {
                return Task.FromResult(false);
            }

            var touched = new Entry(current.Data with { LastSeenAt = seenAt }, clock.GetUtcNow() + timeToLive);
            if (_entries.TryUpdate(id, touched, current))
            {
                return Task.FromResult(true);
            }
        }
    }

    public Task DeleteAsync(string id, CancellationToken ct)
    {
        _entries.TryRemove(id, out _);
        _locks.TryRemove(id, out _);
        return Task.CompletedTask;
    }

    public async Task<IAsyncDisposable?> TryLockAsync(string id, TimeSpan lease, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(TimeSpan.Zero, ct))
        {
            return null;
        }

        return new Release(gate);
    }

    private sealed class Release(SemaphoreSlim gate) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }

            return ValueTask.CompletedTask;
        }
    }
}
