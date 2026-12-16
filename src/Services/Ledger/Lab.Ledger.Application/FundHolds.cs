using Lab.Application;
using Lab.EventSourcing;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Lab.Tenancy;

namespace Lab.Ledger.Application;

public sealed record PlaceFundHoldCommand(
    string TenantId, Guid CustomerId, string Currency, long AmountMinor, string Merchant, int ExpiresInSeconds, string IdempotencyKey)
    : ICommand<Guid>, IIdempotentCommand;

public sealed record CaptureFundHoldCommand(Guid HoldId, long AmountMinor, string IdempotencyKey) : ICommand<Unit>, IIdempotentCommand;

public sealed record ReleaseFundHoldCommand(Guid HoldId, string IdempotencyKey) : ICommand<Unit>, IIdempotentCommand;

public static class FundHoldIds
{
    /// <summary>
    /// The hold id comes from the tenant and the Idempotency-Key, so a retry after a crash, even in another process with an empty idempotency
    /// cache, lands on the same hold and the same journal references instead of setting money aside twice.
    /// </summary>
    public static Guid For(string tenantId, string idempotencyKey) => DerivedId.For("fund-hold", tenantId, idempotencyKey);
}

public sealed class FundHoldHandlers(
    LedgerExecutor<FundHold> executor, IAggregateRepository<FundHold, Guid> holds, IJournalStore journals, IFundHoldSchedule schedule, TenantCatalog tenants, TimeProvider time,
    KeyedEffects effects)
    : ICommandHandler<PlaceFundHoldCommand, Guid>,
      ICommandHandler<CaptureFundHoldCommand, Unit>,
      ICommandHandler<ReleaseFundHoldCommand, Unit>
{
    private static EventMetadata Meta(string? key = null) => new(CausationId: key);

    /// <summary>
    /// The due row is written first, then the money is set aside, then the event lands. A crash after the row leaves something the worker
    /// will find; a crash after the money leaves a row that can rebuild the hold; nothing is ever set aside without a due time.
    /// </summary>
    public async Task<Result<Guid>> HandleAsync(PlaceFundHoldCommand c, CancellationToken ct)
    {
        if (tenants.Admit(c.TenantId, c.Currency) is { IsFailure: true } refused)
        {
            return refused.Error;
        }

        if (c.Currency is not { Length: 3 } || !Currency.TryFrom(c.Currency.ToUpperInvariant(), out var currency))
        {
            return LedgerErrors.InvalidCurrency;
        }

        if (c.ExpiresInSeconds <= 0 || c.ExpiresInSeconds > FundHoldPolicy.MaxTerm.TotalSeconds)
        {
            return FundHoldErrors.InvalidExpiry;
        }

        var id = FundHoldIds.For(c.TenantId, c.IdempotencyKey);
        if (await holds.LoadAsync(id, ct) is { } known)
        {
            return SameRequest(known, c, currency) ? id : FundHoldErrors.KeyReused;
        }

        var now = time.GetUtcNow();
        var hold = FundHold.Place(id, c.CustomerId, c.TenantId, Money.Of(c.AmountMinor, currency), c.Merchant, now.AddSeconds(c.ExpiresInSeconds), now);
        if (hold.IsFailure)
        {
            return hold.Error;
        }

        var journal = Books.PlaceHold(hold.Value, now);
        if (journal.IsFailure)
        {
            return journal.Error;
        }

        await schedule.ScheduleAsync(
            new FundHoldDue(id, c.TenantId, c.CustomerId, currency.Code, c.AmountMinor, c.Merchant, now, hold.Value.ExpiresAt), ct);

        var created = await executor.CreateAsync(hold.Value, journal.Value, Meta(c.IdempotencyKey), ct);
        if (created.IsFailure)
        {
            if (created.Error.Code == "aggregate.already_exists" && await holds.LoadAsync(id, ct) is { } raced)
            {
                return SameRequest(raced, c, currency) ? id : FundHoldErrors.KeyReused;
            }

            await schedule.CloseAsync(id, FundHoldOutcomes.NeverPlaced, now, ct);
            return created.Error;
        }

        await schedule.ReopenAsync(id, ct);
        return id;
    }

    public async Task<Result<Unit>> HandleAsync(CaptureFundHoldCommand c, CancellationToken ct)
    {
        var result = await executor.ExecuteAsync(c.HoldId, h =>
        {
            var now = time.GetUtcNow();
            var captured = h.Capture(c.AmountMinor, now);
            if (captured.IsFailure)
            {
                return captured.Error;
            }

            var journal = Books.CaptureHold(h, c.AmountMinor, now);
            return journal.IsFailure ? journal.Error : journal.Value;
        }, Meta(c.IdempotencyKey), ct);

        if (result.IsFailure && result.Error.Code == "fund_hold.wrong_state" && await CapturedAsRequestedAsync(c, ct))
        {
            result = Result.Success();
        }

        return await AfterCloseAsync(c.HoldId, result, FundHoldOutcomes.Captured, ct);
    }

    /// <summary>
    /// The worker may record a capture from the book before the capture appends its own event. The capture then finds the hold already
    /// captured; when the close in the book is exactly these lines, the money moved as asked and the answer is success.
    /// </summary>
    private async Task<bool> CapturedAsRequestedAsync(CaptureFundHoldCommand c, CancellationToken ct)
    {
        if (await holds.LoadAsync(c.HoldId, ct) is not { Status: FundHoldStatus.Captured } hold || hold.Captured != c.AmountMinor)
        {
            return false;
        }

        var expected = Books.CaptureHold(hold, c.AmountMinor, time.GetUtcNow());
        return expected.IsSuccess && await journals.ByReferenceAsync(hold.TenantId, Books.CloseReference(hold.Id), ct) is { } close
            && JournalRules.SameLines(close, expected.Value);
    }

    public async Task<Result<Unit>> HandleAsync(ReleaseFundHoldCommand c, CancellationToken ct)
    {
        var result = await executor.ExecuteAsync(c.HoldId, h =>
        {
            var now = time.GetUtcNow();
            var released = h.Release(now);
            if (released.IsFailure)
            {
                return released.Error;
            }

            var journal = Books.ReturnHold(h, expired: false, now);
            return journal.IsFailure ? journal.Error : journal.Value;
        }, Meta(c.IdempotencyKey), ct);

        if (result.IsFailure && result.Error.Code == "fund_hold.wrong_state")
        {
            result = await effects.OrAppliedAsync(result, KeyedSteps.ReleaseFundHold, c.HoldId, c.IdempotencyKey, ct);
        }

        return await AfterCloseAsync(c.HoldId, result, FundHoldOutcomes.Released, ct);
    }

    /// <summary>The book refused the close lines because another close got there first. If that was the expiry, say so plainly.</summary>
    private async Task<Result<Unit>> AfterCloseAsync(Guid id, Result result, string outcome, CancellationToken ct)
    {
        if (result.IsSuccess)
        {
            await schedule.CloseAsync(id, outcome, time.GetUtcNow(), ct);
            return Unit.Value;
        }

        if (result.Error.Code != LedgerErrors.ReferenceReused.Code)
        {
            return result.Error;
        }

        var hold = await holds.LoadAsync(id, ct);
        return hold is not null && (hold.Status == FundHoldStatus.Expired || hold.IsDue(time.GetUtcNow()))
            ? FundHoldErrors.Expired
            : FundHoldErrors.AlreadyClosed;
    }

    private static bool SameRequest(FundHold hold, PlaceFundHoldCommand c, Currency currency) =>
        hold.CustomerId == c.CustomerId && hold.Currency == currency.Code && hold.Amount == c.AmountMinor && hold.Merchant == c.Merchant;
}

/// <summary>
/// Expires the holds whose due time passed. It runs in every replica and after every restart from the durable schedule, never from a timer
/// in memory. Each step is safe to repeat: the close journal has one reference per hold, and the event is appended at the revision it read.
/// </summary>
public sealed class FundHoldExpiry(
    LedgerExecutor<FundHold> executor, IAggregateRepository<FundHold, Guid> holds, IJournalStore journals, IFundHoldSchedule schedule, TimeProvider time,
    IFaultPoint faults)
{
    public const int BatchSize = 100;

    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var expired = 0;
        foreach (var due in await schedule.ClaimDueAsync(time.GetUtcNow(), BatchSize, Lease, ct))
        {
            if (await ProcessAsync(due, ct) == FundHoldOutcomes.Expired)
            {
                expired++;
            }
        }

        return expired;
    }

    /// <summary>Returns how the hold ended, or null when it is not settled yet and the row stays for the next pass.</summary>
    public async Task<string?> ProcessAsync(FundHoldDue due, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var hold = await holds.LoadAsync(due.HoldId, ct) ?? await RecoverAsync(due, ct);
        if (hold is null)
        {
            return await NeverPlacedAsync(due, now, ct);
        }

        if (hold.Status != FundHoldStatus.Active)
        {
            return await CloseAsync(hold, now, ct);
        }

        if (!hold.IsDue(now))
        {
            return null;
        }

        await faults.ReachAsync(LedgerFaultPoint.ExpiryBeforeClose, hold.Id, ct);
        var result = await executor.ExecuteAsync(hold.Id, h =>
        {
            var expired = h.Expire(now);
            if (expired.IsFailure)
            {
                return expired.Error;
            }

            var journal = Books.ReturnHold(h, expired: true, now);
            return journal.IsFailure ? journal.Error : journal.Value;
        }, EventMetadata.Empty, ct);

        if (result.IsFailure && result.Error.Code == LedgerErrors.ReferenceReused.Code)
        {
            await AdoptCloseFromBookAsync(hold, ct);
        }
        else if (result.IsFailure && result.Error.Code != "fund_hold.wrong_state")
        {
            return null;
        }

        var settled = await holds.LoadAsync(hold.Id, ct);
        return settled is null || settled.Status == FundHoldStatus.Active ? null : await CloseAsync(settled, now, ct);
    }

    /// <summary>The money was set aside but the placement died before its event: record the hold from the due row so it can be expired.</summary>
    private async Task<FundHold?> RecoverAsync(FundHoldDue due, CancellationToken ct)
    {
        if (await journals.ByReferenceAsync(due.TenantId, Books.PlaceReference(due.HoldId), ct) is null || !Currency.TryFrom(due.Currency, out var currency))
        {
            return null;
        }

        var rebuilt = FundHold.Place(due.HoldId, due.CustomerId, due.TenantId, Money.Of(due.Amount, currency), due.Merchant, due.DueAt, due.PlacedAt);
        if (rebuilt.IsFailure)
        {
            return null;
        }

        var journal = Books.PlaceHold(rebuilt.Value, due.PlacedAt);
        if (journal.IsFailure)
        {
            return null;
        }

        await executor.CreateAsync(rebuilt.Value, journal.Value, EventMetadata.Empty, ct);
        return await holds.LoadAsync(due.HoldId, ct);
    }

    /// <summary>
    /// The row is closed before the book is read again. A placement that was only slow posts its journal and then reopens the row, so either
    /// this second read sees the journal or the placement sees the closed row: the hold cannot end up active with nobody to expire it.
    /// </summary>
    private async Task<string?> NeverPlacedAsync(FundHoldDue due, DateTimeOffset now, CancellationToken ct)
    {
        await schedule.CloseAsync(due.HoldId, FundHoldOutcomes.NeverPlaced, now, ct);
        if (await journals.ByReferenceAsync(due.TenantId, Books.PlaceReference(due.HoldId), ct) is not null)
        {
            await schedule.ReopenAsync(due.HoldId, ct);
            return null;
        }

        return FundHoldOutcomes.NeverPlaced;
    }

    /// <summary>A capture won the book but died before its event. The book is the truth, so the event that matches it is recorded now.</summary>
    private async Task AdoptCloseFromBookAsync(FundHold hold, CancellationToken ct)
    {
        if (await journals.ByReferenceAsync(hold.TenantId, Books.CloseReference(hold.Id), ct) is not { } close)
        {
            return;
        }

        var captured = Books.CapturedBy(close, hold);
        await executor.ExecuteAsync(hold.Id, h =>
        {
            if (h.Status != FundHoldStatus.Active)
            {
                return FundHoldErrors.WrongState(h.Status, "adopt");
            }

            var recorded = captured > 0 ? h.Capture(captured, close.At) : h.Release(close.At);
            return recorded.IsFailure ? recorded.Error : (Journal?)null;
        }, EventMetadata.Empty, ct);
    }

    private async Task<string> CloseAsync(FundHold hold, DateTimeOffset now, CancellationToken ct)
    {
        var outcome = hold.Status switch
        {
            FundHoldStatus.Captured => FundHoldOutcomes.Captured,
            FundHoldStatus.Released => FundHoldOutcomes.Released,
            _ => FundHoldOutcomes.Expired,
        };
        await schedule.CloseAsync(hold.Id, outcome, now, ct);
        return outcome;
    }
}
