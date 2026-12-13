using Lab.SharedKernel;

namespace Lab.EventSourcing;

/// <summary>
/// How a command retries after losing an expected-revision race. The default is five immediate attempts. A positive backoff waits a random
/// time between zero and the cap (doubling from 2 ms per attempt) before reloading, which spreads out callers that collided.
/// </summary>
public sealed record ConcurrencyRetry(int MaxAttempts, TimeSpan MaxBackoff)
{
    public static ConcurrencyRetry Default { get; } = new(5, TimeSpan.Zero);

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
/// Load, decide, save with optimistic concurrency retry. Every command handler of every
/// aggregate goes through here, so the retry policy lives in exactly one place.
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

        for (var attempt = 1; attempt <= policy.MaxAttempts; attempt++)
        {
            span?.SetTag("aggregate.attempts", attempt);
            var aggregate = await repository.LoadAsync(id, ct);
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
            catch (ConcurrencyException) when (attempt < policy.MaxAttempts)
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
