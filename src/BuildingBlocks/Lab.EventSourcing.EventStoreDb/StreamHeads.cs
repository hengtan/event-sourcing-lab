using EventStore.Client;

namespace Lab.EventSourcing.EventStoreDb;

/// <summary>
/// Reads the raw payload of revision 0 of a stream, which an <see cref="IStreamHeadUpcaster"/> needs to lift an old event. It is read only
/// when such an event shows up, and a stream's first event never changes, so a cached copy can never go stale. When revision 0 is no
/// longer readable, for example after a truncate-before, the first event still there is not taken in its place: the head comes back
/// empty and the upcaster fails closed.
/// </summary>
internal sealed class StreamHeads(EventStoreClient client, int capacity = 10_000)
{
    private readonly Dictionary<string, byte[]> _cache = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public async ValueTask<byte[]> ReadAsync(string stream, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(stream, out var cached))
            {
                return cached;
            }
        }

        var result = client.ReadStreamAsync(Direction.Forwards, stream, StreamPosition.Start, maxCount: 1, cancellationToken: ct);
        var head = Array.Empty<byte>();
        if (await result.ReadState != ReadState.StreamNotFound)
        {
            await foreach (var resolved in result)
            {
                if (resolved.Event.EventNumber == StreamPosition.Start)
                {
                    head = resolved.Event.Data.ToArray();
                }
            }
        }

        Remember(stream, head);
        return head;
    }

    public void Remember(string stream, byte[] head)
    {
        if (head.Length == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_cache.Count >= capacity)
            {
                _cache.Clear();
            }

            _cache[stream] = head;
        }
    }
}
