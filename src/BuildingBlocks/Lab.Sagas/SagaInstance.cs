using Lab.SharedKernel;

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

/// <summary>The step a parked saga stopped on, and whether it stopped while undoing it (compensation) or while running it.</summary>
public sealed record SagaParking(string Step, bool Compensating);

public static class SagaErrors
{
    public static readonly Error NotParked = Error.Conflict(
        "saga.not_parked", "Only a saga parked in NeedsAttention can be resumed or compensated by hand, and this one is not parked.");

    public static readonly Error PastPivot = Error.Conflict(
        "saga.past_pivot", "The saga already passed its pivot, so there is nothing a compensation may undo. Resume it instead.");

    public static readonly Error OutcomeUnknown = Error.Conflict(
        "saga.outcome_unknown",
        "The saga parked on a step whose outcome is unknown, so a compensation could refund money that never left or undo a transfer whose money " +
        "already arrived. Resume it instead: the step runs again with the same idempotency key and its real outcome decides what follows.");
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
