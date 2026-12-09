namespace Lab.EventSourcing;

public abstract class AggregateRoot<TId> where TId : notnull
{
    private readonly List<IDomainEvent> _uncommitted = [];

    public TId Id { get; protected set; } = default!;

    /// <summary>Revision of the last persisted event. -1 means the aggregate was never saved.</summary>
    public long Version { get; private set; } = -1;

    public IReadOnlyList<IDomainEvent> UncommittedEvents => _uncommitted;

    protected void Raise(IDomainEvent @event)
    {
        When(@event);
        _uncommitted.Add(@event);
    }

    public void LoadFromHistory(IEnumerable<IDomainEvent> history)
    {
        foreach (var @event in history)
        {
            When(@event);
            Version++;
        }
    }

    internal void RestoreVersion(long version) => Version = version;

    public void MarkCommitted()
    {
        Version += _uncommitted.Count;
        _uncommitted.Clear();
    }

    protected abstract void When(IDomainEvent @event);
}
