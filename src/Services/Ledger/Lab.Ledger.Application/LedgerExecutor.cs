using Lab.EventSourcing;
using Lab.SharedKernel;

namespace Lab.Ledger.Application;

/// <summary>
/// Moves an aggregate and the book together without a distributed transaction. The journal is posted first, under a reference
/// that is the same on every retry, and the event is appended second. A crash in between leaves a journal that the retry posts again
/// as a no-op and then the event lands. The other order would leave an event with no money behind it, which is the worse failure.
/// The <see cref="IFaultPoint"/> calls mark the three places where a crash or a concurrent command leaves the two stores apart; in
/// production they do nothing.
/// </summary>
public sealed class LedgerExecutor<TAggregate>(IAggregateRepository<TAggregate, Guid> repository, IJournalStore journals, IFaultPoint faults)
    where TAggregate : AggregateRoot<Guid>
{
    private const int MaxAttempts = 5;

    /// <summary>
    /// <paramref name="posted"/> is called each time the book inserts the journal for this call, never when it answers
    /// <see cref="PostOutcome.Duplicate"/>: a duplicate may be lines another request posted, so it proves nothing about this one.
    /// </summary>
    public async Task<Result> ExecuteAsync(
        Guid id, Func<TAggregate, Result<Domain.Journal?>> decide, EventMetadata? metadata, CancellationToken ct, Action? posted = null)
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

            if (decision.Value is { } journal)
            {
                var outcome = await journals.PostAsync(journal, ct);
                if (outcome.IsFailure)
                {
                    return outcome.Error;
                }

                if (outcome.Value == PostOutcome.Posted)
                {
                    posted?.Invoke();
                }

                await faults.ReachAsync(LedgerFaultPoint.AfterJournalPost, id, ct);
            }

            try
            {
                await faults.ReachAsync(LedgerFaultPoint.BeforeEventAppend, id, ct);
                await repository.SaveAsync(aggregate, metadata, ct);
                await faults.ReachAsync(LedgerFaultPoint.AfterEventAppend, id, ct);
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
        if (journal is not null)
        {
            if (await journals.PostAsync(journal, ct) is { IsFailure: true } refused)
            {
                return refused.Error;
            }

            await faults.ReachAsync(LedgerFaultPoint.AfterJournalPost, aggregate.Id, ct);
        }

        try
        {
            await faults.ReachAsync(LedgerFaultPoint.BeforeEventAppend, aggregate.Id, ct);
            await repository.SaveAsync(aggregate, metadata, ct);
            await faults.ReachAsync(LedgerFaultPoint.AfterEventAppend, aggregate.Id, ct);
            return Result.Success();
        }
        catch (ConcurrencyException)
        {
            return Error.Conflict("aggregate.already_exists", $"{typeof(TAggregate).Name} already exists.");
        }
    }
}
