using System.Diagnostics;
using Lab.SharedKernel;

namespace Lab.Messaging;

public sealed record OutboxMessage(Guid Id, string Type, string Payload, string? Key, DateTimeOffset CreatedAt, string? CorrelationId = null)
{
    /// <summary>W3C traceparent of the span that staged the message. Stored with the row so the trace survives the relay or CDC hop.</summary>
    public string? TraceParent { get; init; } = Activity.Current?.Id;
}

public readonly record struct OutboxBacklog(long Pending, double OldestAgeSeconds);

public interface IOutboxStore
{
    /// <summary>How many rows wait and how long the oldest has waited. Stores that cannot tell report an empty backlog.</summary>
    Task<OutboxBacklog> GetBacklogAsync(CancellationToken ct) => Task.FromResult(default(OutboxBacklog));

    /// <summary>Must run inside the same transaction as the business write.</summary>
    Task AddAsync(OutboxMessage message, CancellationToken ct);

    Task<IReadOnlyList<OutboxMessage>> FetchPendingAsync(int batchSize, CancellationToken ct);

    Task MarkPublishedAsync(Guid id, CancellationToken ct);
}

public interface IMessagePublisher
{
    Task PublishAsync(OutboxMessage message, CancellationToken ct);
}

/// <summary>Polling relay. Delivery is at least once: a crash between publish and mark re-sends.</summary>
public sealed class OutboxProcessor(IOutboxStore store, IMessagePublisher publisher)
{
    public async Task<int> ProcessBatchAsync(int batchSize, CancellationToken ct)
    {
        var pending = await store.FetchPendingAsync(batchSize, ct);
        var published = 0;

        foreach (var message in pending)
        {
            await publisher.PublishAsync(message, ct);
            await store.MarkPublishedAsync(message.Id, ct);
            LabMetrics.OutboxRelayed();
            published++;
        }

        return published;
    }

    public async Task RefreshBacklogAsync(CancellationToken ct)
    {
        var backlog = await store.GetBacklogAsync(ct);
        LabMetrics.OutboxBacklog(backlog.Pending, backlog.OldestAgeSeconds);
    }
}
