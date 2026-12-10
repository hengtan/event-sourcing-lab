using Lab.SharedKernel;

namespace Lab.EventSourcing;

/// <summary>
/// Load, decide, save with optimistic concurrency retry. Every command handler of every
/// aggregate goes through here, so the retry policy lives in exactly one place.
/// </summary>
public sealed class AggregateExecutor<TAggregate, TId>(IAggregateRepository<TAggregate, TId> repository)
    where TAggregate : AggregateRoot<TId>
    where TId : notnull
{
    private const int MaxAttempts = 5;

    private static EventMetadata WithCorrelation(EventMetadata? metadata) =>
        (metadata ?? EventMetadata.Empty) with { CorrelationId = metadata?.CorrelationId ?? CorrelationContext.Current };

    public async Task<Result> ExecuteAsync(
        TId id,
        Func<TAggregate, Result> decide,
        EventMetadata? metadata,
        CancellationToken ct,
        (string Key, object? Value)[]? tags = null)
    {
        using var span = LabTelemetry.Source.StartActivity($"{typeof(TAggregate).Name}.execute");
        span?.SetTag("aggregate.id", $"{id}");
        foreach (var (key, value) in tags ?? [])
        {
            span?.SetTag(key, value);
        }

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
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
            catch (ConcurrencyException) when (attempt < MaxAttempts)
            {
                LabMetrics.ConcurrencyRetried(typeof(TAggregate).Name);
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
