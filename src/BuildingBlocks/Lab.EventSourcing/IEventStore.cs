using Lab.SharedKernel;

namespace Lab.EventSourcing;

public sealed record EventMetadata(string? CorrelationId = null, string? CausationId = null)
{
    public static readonly EventMetadata Empty = new();
}

public sealed record NewEvent(IDomainEvent Data, EventMetadata Metadata);

public sealed record StoredEvent(long Revision, IDomainEvent Data, EventMetadata Metadata);

public interface IEventStore
{
    /// <summary>Reads a stream forward. Returns an empty list when the stream does not exist.</summary>
    Task<IReadOnlyList<StoredEvent>> ReadStreamAsync(StreamId stream, long fromRevision, CancellationToken ct);

    /// <summary>The newest event of a stream, or null when the stream does not exist. One read, whatever the length of the stream.</summary>
    Task<StoredEvent?> ReadLastAsync(StreamId stream, CancellationToken ct);

    /// <summary>
    /// Appends atomically. Throws <see cref="ConcurrencyException"/> when the expected revision does not hold, and
    /// <see cref="AppendOutcomeUnknownException"/> when the store stopped answering before it said whether the append was committed.
    /// </summary>
    Task<long> AppendAsync(StreamId stream, ExpectedRevision expected, IReadOnlyList<NewEvent> events, CancellationToken ct);
}

public sealed class ConcurrencyException(StreamId stream, ExpectedRevision expected)
    : Exception($"Concurrency conflict on stream '{stream}' (expected {expected.Kind} {expected.Value}).")
{
    public StreamId Stream { get; } = stream;
    public ExpectedRevision Expected { get; } = expected;
}

/// <summary>
/// The store may or may not have committed the append: the call ran out of time, or the connection dropped, after the events were sent.
/// The expected revision still holds either way, so at most one append of that revision can ever land. See docs/CONTA-QUENTE.md.
/// </summary>
public sealed class AppendOutcomeUnknownException(StreamId stream, ExpectedRevision expected, Exception? innerException = null)
    : StoreOutcomeUnknownException(
        $"The append to stream '{stream}' (expected {expected.Kind} {expected.Value}) may or may not have been committed.", innerException)
{
    public StreamId Stream { get; } = stream;
    public ExpectedRevision Expected { get; } = expected;
}
