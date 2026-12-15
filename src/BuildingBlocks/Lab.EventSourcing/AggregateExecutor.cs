using System.Runtime.ExceptionServices;
using Lab.SharedKernel;

namespace Lab.EventSourcing;

/// <summary>
/// How a command retries after losing an expected-revision race. The default is five immediate attempts. A positive backoff waits a random
/// time between zero and the cap (doubling from 2 ms per attempt) before reloading, which spreads out callers that collided.
/// <see cref="UnknownOutcome"/> also treats an append whose outcome is unknown as a lost race: reload, decide again, save. That is exactly
/// once only for a decision that finds its own committed effect in the reloaded aggregate and then raises nothing, so a command opts in only
/// after that was checked for it (<see cref="Keyed"/>). Unknown outcomes spend their own budget, never <see cref="MaxAttempts"/>, which
/// counts conflicts only. See docs/CONTA-QUENTE.md.
/// </summary>
public sealed record ConcurrencyRetry(int MaxAttempts, TimeSpan MaxBackoff)
{
    public static ConcurrencyRetry Default { get; } = new(5, TimeSpan.Zero);

    public static ConcurrencyRetry Keyed { get; } = Default.Resolving(UnknownOutcomeBudget.Default);

    public UnknownOutcomeBudget? UnknownOutcome { get; init; }

    public bool ResolvesUnknownOutcome => UnknownOutcome is not null;

    public ConcurrencyRetry Resolving(UnknownOutcomeBudget budget) => this with { UnknownOutcome = budget };

    public TimeSpan DelayBefore(int nextAttempt)
    {
        if (MaxBackoff <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var ceiling = Math.Min(MaxBackoff.TotalMilliseconds, 2 * Math.Pow(2, Math.Min(nextAttempt, 20)));
        return TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * ceiling);
    }
}

/// <summary>
/// What one execution may spend on appends whose outcome is unknown. At most <see cref="MaxRedecides"/> reloads, each after a jittered wait
/// between <see cref="MinBackoff"/> and <see cref="MaxBackoff"/> that applies whatever the conflict backoff says, because the store that just
/// timed out needs room. No re-decide starts once <see cref="ElapsedCap"/> has passed since the first unknown outcome of the execution
/// (measured on <see cref="Clock"/>). It counts from there, not from the start, because the first unknown outcome itself only arrives once
/// the client deadline has run out; the cap bounds what comes after it, which keeps the request under the 30 s after which the idempotency
/// store hands the key to a twin.
/// When the budget is spent the unknown outcome reaches the caller. See docs/CONTA-QUENTE.md.
/// </summary>
public sealed record UnknownOutcomeBudget(int MaxRedecides, TimeSpan MinBackoff, TimeSpan MaxBackoff, TimeSpan ElapsedCap)
{
    public static UnknownOutcomeBudget Default { get; } =
        new(2, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(1000), TimeSpan.FromSeconds(8));

    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public TimeSpan DelayAt(double unit) =>
        MaxBackoff <= MinBackoff ? MinBackoff : MinBackoff + (MaxBackoff - MinBackoff) * Math.Clamp(unit, 0d, 1d);

    public TimeSpan NextDelay() => DelayAt(Random.Shared.NextDouble());
}

/// <summary>
/// Load, decide, save with optimistic concurrency retry. Every command handler of every
/// aggregate goes through here, so the retry policy lives in exactly one place. Once an append of this execution ended with an unknown
/// outcome, the execution never answers a conflict: running out of conflict attempts, or a reload the store cannot answer, rethrows that
/// unknown outcome, because the effect may already be committed. See docs/CONTA-QUENTE.md.
/// </summary>
public sealed class AggregateExecutor<TAggregate, TId>(IAggregateRepository<TAggregate, TId> repository)
    where TAggregate : AggregateRoot<TId>
    where TId : notnull
{
    private static EventMetadata WithCorrelation(EventMetadata? metadata) =>
        (metadata ?? EventMetadata.Empty) with { CorrelationId = metadata?.CorrelationId ?? CorrelationContext.Current };

    public async Task<Result> ExecuteAsync(
        TId id,
        Func<TAggregate, Result> decide,
        EventMetadata? metadata,
        CancellationToken ct,
        (string Key, object? Value)[]? tags = null,
        ConcurrencyRetry? retry = null)
    {
        var policy = retry ?? ConcurrencyRetry.Default;
        using var span = LabTelemetry.Source.StartActivity($"{typeof(TAggregate).Name}.execute");
        span?.SetTag("aggregate.id", $"{id}");
        foreach (var (key, value) in tags ?? [])
        {
            span?.SetTag(key, value);
        }

        long? firstUnknownAt = null;
        AppendOutcomeUnknownException? unknown = null;
        var redecides = 0;
        for (var attempt = 1; attempt <= policy.MaxAttempts + redecides; attempt++)
        {
            span?.SetTag("aggregate.attempts", attempt);
            TAggregate? aggregate;
            try
            {
                aggregate = await repository.LoadAsync(id, ct);
            }
            catch (StoreUnavailableException) when (unknown is not null)
            {
                ExceptionDispatchInfo.Throw(unknown);
                throw;
            }

            if (aggregate is null)
            {
                LabMetrics.CommandExecuted(typeof(TAggregate).Name, "not_found");
                return Error.NotFound("aggregate.not_found", $"{typeof(TAggregate).Name} '{id}' was not found.");
            }

            span?.SetTag("aggregate.version.before", aggregate.Version);
            var outcome = decide(aggregate);
            if (outcome.IsFailure)
            {
                span?.SetTag("command.rejected", outcome.Error.Code);
                LabMetrics.CommandExecuted(typeof(TAggregate).Name, "rejected");
                return outcome;
            }

            try
            {
                span?.SetTag("aggregate.events", string.Join(",", aggregate.UncommittedEvents.Select(e => e.GetType().Name)));
                await repository.SaveAsync(aggregate, WithCorrelation(metadata), ct);
                span?.SetTag("aggregate.version.after", aggregate.Version);
                LabMetrics.CommandExecuted(typeof(TAggregate).Name, "ok");
                return outcome;
            }
            catch (ConcurrencyException) when (attempt < policy.MaxAttempts + redecides)
            {
                LabMetrics.ConcurrencyRetried(typeof(TAggregate).Name);
                var delay = policy.DelayBefore(attempt + 1);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, ct);
                }
            }
            catch (ConcurrencyException)
            {
                break;
            }
            catch (AppendOutcomeUnknownException e) when (policy.UnknownOutcome is { } budget)
            {
                unknown = e;
                firstUnknownAt ??= budget.Clock.GetTimestamp();
                var delay = budget.NextDelay();
                if (redecides >= budget.MaxRedecides || budget.Clock.GetElapsedTime(firstUnknownAt.Value) + delay >= budget.ElapsedCap)
                {
                    LabMetrics.CommandExecuted(typeof(TAggregate).Name, "outcome_unknown");
                    throw;
                }

                redecides++;
                span?.SetTag("aggregate.outcome_unknown", redecides);
                LabMetrics.AppendOutcomeUnknown(typeof(TAggregate).Name);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, ct);
                }
            }
        }

        if (unknown is not null)
        {
            LabMetrics.CommandExecuted(typeof(TAggregate).Name, "outcome_unknown");
            ExceptionDispatchInfo.Throw(unknown);
        }

        LabMetrics.CommandExecuted(typeof(TAggregate).Name, "conflict");
        return Error.Conflict("aggregate.concurrency", "The resource was changed by another request. Try again.");
    }

    public async Task<Result> CreateAsync(TAggregate aggregate, EventMetadata? metadata, CancellationToken ct)
    {
        try
        {
            await repository.SaveAsync(aggregate, WithCorrelation(metadata), ct);
            return Result.Success();
        }
        catch (ConcurrencyException)
        {
            return Error.Conflict("aggregate.already_exists", $"{typeof(TAggregate).Name} already exists.");
        }
    }
}
