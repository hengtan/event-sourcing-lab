namespace Lab.EventSourcing;

public sealed class EventSourcedRepository<TAggregate, TId>(IEventStore store, string category)
    : IAggregateRepository<TAggregate, TId>
    where TAggregate : AggregateRoot<TId>
    where TId : notnull
{
    public async Task<TAggregate?> LoadAsync(TId id, CancellationToken ct)
    {
        var events = await store.ReadStreamAsync(StreamId.For(category, id), 0, ct);
        if (events.Count == 0)
        {
            return null;
        }

        var aggregate = (TAggregate)Activator.CreateInstance(typeof(TAggregate), nonPublic: true)!;
        aggregate.LoadFromHistory(events.Select(e => e.Data));
        return aggregate;
    }

    public async Task SaveAsync(TAggregate aggregate, EventMetadata? metadata, CancellationToken ct)
    {
        if (aggregate.UncommittedEvents.Count == 0)
        {
            return;
        }

        var expected = aggregate.Version < 0 ? ExpectedRevision.NoStream : ExpectedRevision.At(aggregate.Version);
        var meta = metadata ?? EventMetadata.Empty;
        var batch = aggregate.UncommittedEvents.Select(e => new NewEvent(e, meta)).ToList();

        await store.AppendAsync(StreamId.For(category, aggregate.Id), expected, batch, ct);
        aggregate.MarkCommitted();
    }
}
