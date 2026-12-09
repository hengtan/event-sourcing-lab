namespace Lab.EventSourcing;

public interface IAggregateRepository<TAggregate, in TId>
    where TAggregate : AggregateRoot<TId>
    where TId : notnull
{
    Task<TAggregate?> LoadAsync(TId id, CancellationToken ct);

    Task SaveAsync(TAggregate aggregate, EventMetadata? metadata, CancellationToken ct);
}
