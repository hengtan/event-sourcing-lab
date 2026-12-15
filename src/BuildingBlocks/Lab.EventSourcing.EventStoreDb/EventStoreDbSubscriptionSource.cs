using EventStore.Client;

namespace Lab.EventSourcing.EventStoreDb;

/// <summary>Follows the system category stream ($ce-account), which needs EventStoreDB projections enabled.</summary>
public sealed class EventStoreDbSubscriptionSource(EventStoreClient client, EventSerializer serializer) : IEventSubscriptionSource
{
    public async Task SubscribeAsync(
        string category,
        long? afterPosition,
        Func<SubscribedEvent, CancellationToken, Task> handler,
        CancellationToken ct)
    {
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heads = new StreamHeads(client);
        var from = afterPosition is null ? FromStream.Start : FromStream.After(StreamPosition.FromInt64(afterPosition.Value));

        using var subscription = await client.SubscribeToStreamAsync(
            $"$ce-{category}",
            from,
            async (_, resolved, token) =>
            {
                var e = resolved.Event;
                if (e.EventType.StartsWith('$'))
                {
                    return;
                }

                if (e.EventNumber == StreamPosition.Start)
                {
                    heads.Remember(e.EventStreamId, e.Data.ToArray());
                }

                var head = serializer.NeedsStreamHead(e.EventType) ? await heads.ReadAsync(e.EventStreamId, token) : [];
                await handler(
                    new SubscribedEvent(
                        resolved.OriginalEventNumber.ToInt64(),
                        new StreamId(e.EventStreamId),
                        e.EventNumber.ToInt64(),
                        serializer.Deserialize(e.EventType, e.Data.Span, head),
                        EventSerializer.DeserializeMetadata(e.Metadata.Span)),
                    token);
            },
            resolveLinkTos: true,
            subscriptionDropped: (_, reason, ex) =>
            {
                if (reason == SubscriptionDroppedReason.Disposed)
                {
                    dropped.TrySetResult();
                }
                else
                {
                    dropped.TrySetException(ex ?? new InvalidOperationException($"Subscription dropped: {reason}"));
                }
            },
            cancellationToken: ct);

        await using var registration = ct.Register(() => dropped.TrySetCanceled(ct));
        await dropped.Task;
    }
}
