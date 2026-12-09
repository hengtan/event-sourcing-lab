using Lab.EventSourcing;

namespace Lab.InMemory;

public sealed class InMemoryEventStore : IEventStore
{
    private readonly Dictionary<StreamId, List<StoredEvent>> _streams = [];
    private readonly Lock _gate = new();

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

    public Task<long> AppendAsync(StreamId stream, ExpectedRevision expected, IReadOnlyList<NewEvent> events, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_streams.TryGetValue(stream, out var existing))
            {
                existing = [];
                _streams[stream] = existing;
            }

            var current = existing.Count - 1L;
            if (!expected.IsSatisfiedBy(current))
            {
                throw new ConcurrencyException(stream, expected);
            }

            foreach (var e in events)
            {
                existing.Add(new StoredEvent(existing.Count, e.Data, e.Metadata));
            }

            return Task.FromResult(existing.Count - 1L);
        }
    }
}
