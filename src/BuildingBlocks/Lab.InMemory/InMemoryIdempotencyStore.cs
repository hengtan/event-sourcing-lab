using System.Collections.Concurrent;
using Lab.Application;

namespace Lab.InMemory;

public sealed class InMemoryIdempotencyStore : IIdempotencyStore
{
    private sealed record Entry(string Hash, string? Payload);

    private readonly ConcurrentDictionary<(string Scope, string Key), Entry> _entries = new();

    public Task<IdempotencyBegin> BeginAsync(string scope, string key, string requestHash, CancellationToken ct)
    {
        var entry = new Entry(requestHash, null);
        var existing = _entries.GetOrAdd((scope, key), entry);

        var result = ReferenceEquals(existing, entry)
            ? new IdempotencyBegin(IdempotencyState.Started)
            : existing.Hash != requestHash
                ? new IdempotencyBegin(IdempotencyState.PayloadMismatch)
                : existing.Payload is null
                    ? new IdempotencyBegin(IdempotencyState.InProgress)
                    : new IdempotencyBegin(IdempotencyState.Completed, existing.Payload);

        return Task.FromResult(result);
    }

    public Task CompleteAsync(string scope, string key, string payload, CancellationToken ct)
    {
        _entries.AddOrUpdate((scope, key), _ => new Entry("", payload), (_, current) => current with { Payload = payload });
        return Task.CompletedTask;
    }

    public Task AbortAsync(string scope, string key, CancellationToken ct)
    {
        _entries.TryRemove((scope, key), out _);
        return Task.CompletedTask;
    }
}
