namespace Lab.Sagas;

public enum SagaStatus { Running, Compensating, Completed, Compensated, NeedsAttention }

public sealed record SagaHistoryEntry(string Entry, DateTimeOffset At);

public sealed record SagaInstance(
    Guid Id,
    string Name,
    SagaStatus Status,
    int NextStep,
    int CompensationCursor,
    string ContextJson,
    int Version,
    string? FailureReason,
    IReadOnlyList<string> History,
    DateTimeOffset UpdatedAt,
    string? CorrelationId = null,
    DateTimeOffset? StartedAt = null,
    IReadOnlyList<SagaHistoryEntry>? Timeline = null)
{
    public bool IsTerminal => Status is SagaStatus.Completed or SagaStatus.Compensated or SagaStatus.NeedsAttention;
}

public sealed class SagaConcurrencyException(Guid sagaId)
    : Exception($"Saga '{sagaId}' was modified by another runner.");

public interface ISagaStateStore
{
    Task<SagaInstance?> LoadAsync(Guid sagaId, CancellationToken ct);

    /// <summary>Optimistic save: instance.Version must match the stored version. Returns the persisted instance.</summary>
    Task<SagaInstance> SaveAsync(SagaInstance instance, CancellationToken ct);

    /// <summary>The sagas still in flight (running or compensating), oldest first. What a restarted runner picks up.</summary>
    Task<IReadOnlyList<Guid>> ListOpenAsync(int limit, CancellationToken ct);

    /// <summary>How many sagas are still in flight, counting at most <paramref name="limit"/>. With a tenant, only the sagas whose context carries that TenantId.</summary>
    Task<int> CountOpenAsync(string? tenantId, int limit, CancellationToken ct);
}
