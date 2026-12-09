namespace Lab.EventSourcing;

/// <summary>An event delivered by a category subscription. <see cref="Position"/> is the checkpoint cursor.</summary>
public sealed record SubscribedEvent(long Position, StreamId Stream, long Revision, IDomainEvent Data, EventMetadata Metadata);

public interface IEventSubscriptionSource
{
    /// <summary>
    /// Delivers, in order, every event of every stream of a category after <paramref name="afterPosition"/>
    /// (null means from the beginning). Runs until cancelled and throws when the subscription drops.
    /// </summary>
    Task SubscribeAsync(
        string category,
        long? afterPosition,
        Func<SubscribedEvent, CancellationToken, Task> handler,
        CancellationToken ct);
}
