namespace Lab.EventSourcing;

/// <summary>The first event of one stream, which is the event that created the aggregate and says whose it is.</summary>
public sealed record StreamStart(StreamId Stream, IDomainEvent First);

/// <summary>
/// Lists the streams of a category by their first event. A reconciliation needs it to find a stream that nothing else points at, such as an
/// aggregate whose journals are missing from the book altogether. It reads the whole category, so it belongs to a scheduled job, never to a request.
/// </summary>
public interface IStreamCatalog
{
    Task<IReadOnlyList<StreamStart>> StartsAsync(string category, CancellationToken ct);
}
