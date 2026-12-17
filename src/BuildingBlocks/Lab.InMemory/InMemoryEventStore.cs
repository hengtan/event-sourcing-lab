using Lab.EventSourcing;

namespace Lab.InMemory;

public sealed class InMemoryEventStore : IEventStore, IEventSubscriptionSource, IStreamCatalog
{
    private sealed record LogEntry(long Position, StreamId Stream, StoredEvent Event);

    private readonly Dictionary<StreamId, List<StoredEvent>> _streams = [];
    private readonly List<LogEntry> _log = [];
    private readonly Lock _gate = new();
    private TaskCompletionSource _signal = NewSignal();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<IReadOnlyList<StoredEvent>> ReadStreamAsync(StreamId stream, long fromRevision, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<StoredEvent> slice = _streams.TryGetValue(stream, out var events)
                ? events.Where(e => e.Revision >= fromRevision).ToList()
                : [];
            return Task.FromResult(slice);
        }
    }

    public Task<StoredEvent?> ReadLastAsync(StreamId stream, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_streams.TryGetValue(stream, out var events) && events.Count > 0 ? events[^1] : null);
        }
    }

    public Task<IReadOnlyList<StreamStart>> StartsAsync(string category, CancellationToken ct)
    {
        var prefix = category + "-";
        lock (_gate)
        {
            IReadOnlyList<StreamStart> starts = _streams
                .Where(s => s.Key.Value.StartsWith(prefix, StringComparison.Ordinal) && s.Value.Count > 0)
                .Select(s => new StreamStart(s.Key, s.Value[0].Data))
                .ToList();
            return Task.FromResult(starts);
        }
    }

    public Task<long> AppendAsync(StreamId stream, ExpectedRevision expected, IReadOnlyList<NewEvent> events, CancellationToken ct)
    {
        TaskCompletionSource toRelease;
        long last;

        lock (_gate)
        {
            if (!_streams.TryGetValue(stream, out var existing))
            {
                existing = [];
                _streams[stream] = existing;
            }

            if (!expected.IsSatisfiedBy(existing.Count - 1L))
            {
                throw new ConcurrencyException(stream, expected);
            }

            foreach (var e in events)
            {
                var stored = new StoredEvent(existing.Count, e.Data, e.Metadata);
                existing.Add(stored);
                _log.Add(new LogEntry(_log.Count, stream, stored));
            }

            last = existing.Count - 1L;
            toRelease = _signal;
            _signal = NewSignal();
        }

        toRelease.TrySetResult();
        return Task.FromResult(last);
    }

    public async Task SubscribeAsync(
        string category,
        long? afterPosition,
        Func<SubscribedEvent, CancellationToken, Task> handler,
        CancellationToken ct)
    {
        var next = afterPosition is null ? 0 : afterPosition.Value + 1;
        var prefix = category + "-";

        while (!ct.IsCancellationRequested)
        {
            List<LogEntry> batch;
            Task wait;
            lock (_gate)
            {
                batch = _log.Where(e => e.Position >= next).ToList();
                wait = _signal.Task;
            }

            foreach (var entry in batch)
            {
                if (entry.Stream.Value.StartsWith(prefix, StringComparison.Ordinal))
                {
                    await handler(new SubscribedEvent(entry.Position, entry.Stream, entry.Event.Revision, entry.Event.Data, entry.Event.Metadata), ct);
                }

                next = entry.Position + 1;
            }

            if (batch.Count == 0)
            {
                await wait.WaitAsync(ct);
            }
        }
    }
}
