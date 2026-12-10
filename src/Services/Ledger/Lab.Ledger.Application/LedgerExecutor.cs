using Lab.EventSourcing;
using Lab.SharedKernel;

namespace Lab.Ledger.Application;

/// <summary>
/// Moves an aggregate and the book together without a distributed transaction. The journal is posted first, under a reference
/// that is the same on every retry, and the event is appended second. A crash in between leaves a journal that the retry posts again
/// as a no-op and then the event lands. The other order would leave an event with no money behind it, which is the worse failure.
/// </summary>
public sealed class LedgerExecutor<TAggregate>(IAggregateRepository<TAggregate, Guid> repository, IJournalStore journals)
    where TAggregate : AggregateRoot<Guid>
{
    private const int MaxAttempts = 5;

    public async Task<Result> ExecuteAsync(
        Guid id, Func<TAggregate, Result<Domain.Journal?>> decide, EventMetadata? metadata, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var aggregate = await repository.LoadAsync(id, ct);
            if (aggregate is null)
            {
                return Error.NotFound("aggregate.not_found", $"{typeof(TAggregate).Name} '{id}' was not found.");
            }

            var decision = decide(aggregate);
            if (decision.IsFailure)
            {
                return decision.Error;
            }

            if (decision.Value is { } journal && await journals.PostAsync(journal, ct) is { IsFailure: true } refused)
            {
                return refused.Error;
            }

            try
            {
                await repository.SaveAsync(aggregate, metadata, ct);
                return Result.Success();
            }
            catch (ConcurrencyException) when (attempt < MaxAttempts)
            {
            }
            catch (ConcurrencyException)
            {
                break;
            }
        }

        return Error.Conflict("aggregate.concurrency", "The resource was changed by another request. Try again.");
    }

    public async Task<Result> CreateAsync(TAggregate aggregate, Domain.Journal? journal, EventMetadata? metadata, CancellationToken ct)
    {
        if (journal is not null && await journals.PostAsync(journal, ct) is { IsFailure: true } refused)
        {
            return refused.Error;
        }

        try
        {
            await repository.SaveAsync(aggregate, metadata, ct);
            return Result.Success();
        }
        catch (ConcurrencyException)
        {
            return Error.Conflict("aggregate.already_exists", $"{typeof(TAggregate).Name} already exists.");
        }
    }
}
