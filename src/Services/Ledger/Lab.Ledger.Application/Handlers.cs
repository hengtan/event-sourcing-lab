using Lab.Application;
using Lab.EventSourcing;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Lab.Tenancy;

namespace Lab.Ledger.Application;

public sealed class FundWalletHandler(IJournalStore journals, TenantCatalog tenants, TimeProvider time) : ICommandHandler<FundWalletCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(FundWalletCommand c, CancellationToken ct)
    {
        if (tenants.Admit(c.TenantId, c.Currency) is { IsFailure: true } refused)
        {
            return refused.Error;
        }

        if (c.AmountMinor <= 0)
        {
            return LedgerErrors.ZeroAmount;
        }

        var journal = Books.FundWallet($"fund:{c.TenantId}:{c.IdempotencyKey}", c.TenantId, c.CustomerId, c.Currency.ToUpperInvariant(), c.AmountMinor, time.GetUtcNow());
        if (journal.IsFailure)
        {
            return journal.Error;
        }

        var posted = await journals.PostAsync(journal.Value, ct);
        return posted.IsSuccess ? Unit.Value : posted.Error;
    }
}

public sealed class DepositHandlers(
    LedgerExecutor<TermDeposit> executor, IAggregateRepository<TermDeposit, Guid> deposits, IJournalStore journals, TenantCatalog tenants, TimeProvider time,
    KeyedEffects effects)
    : ICommandHandler<OpenDepositCommand, Guid>,
      ICommandHandler<AdvanceDepositCommand, Unit>,
      ICommandHandler<RedeemDepositCommand, Unit>,
      ICommandHandler<CancelDepositCommand, Unit>
{
    private static EventMetadata Meta(string? key = null) => new(CausationId: key);

    public async Task<Result<Guid>> HandleAsync(OpenDepositCommand c, CancellationToken ct)
    {
        if (tenants.Admit(c.TenantId, c.Currency) is { IsFailure: true } refused)
        {
            return refused.Error;
        }

        var id = DerivedId.For("term-deposit", c.TenantId, c.IdempotencyKey);
        if (await deposits.LoadAsync(id, ct) is { } known)
        {
            return await ResumeAsync(known, c, ct);
        }

        var deposit = TermDeposit.Open(id, c.CustomerId, c.TenantId, c.Currency, c.PrincipalMinor, c.TermDays, c.RewardBasisPoints, c.Merchant, time.GetUtcNow());
        if (deposit.IsFailure)
        {
            return deposit.Error;
        }

        var created = await executor.CreateAsync(deposit.Value, null, Meta(c.IdempotencyKey), ct);
        if (created.IsFailure)
        {
            return created.Error.Code == "aggregate.already_exists" && await deposits.LoadAsync(id, ct) is { } raced
                ? await ResumeAsync(raced, c, ct)
                : created.Error;
        }

        return await DriveOrCancelAsync(id, c.IdempotencyKey, ct);
    }

    /// <summary>A repeat of the same opening takes the deposit on from where it stopped. One that was cancelled stays an error, as its first attempt was.</summary>
    private async Task<Result<Guid>> ResumeAsync(TermDeposit known, OpenDepositCommand c, CancellationToken ct) =>
        !SameDeposit(known, c) ? LedgerErrors.KeyReused
        : known.Status == TermDepositStatus.Cancelled ? DepositErrors.CancelledOnOpen(known.Id)
        : await DriveOrCancelAsync(known.Id, c.IdempotencyKey, ct);

    private async Task<Result<Guid>> DriveOrCancelAsync(Guid id, string key, CancellationToken ct)
    {
        var driven = await DriveAsync(id, key, ct);
        if (driven.IsFailure)
        {
            await executor.ExecuteAsync(id, d => d.Cancel(time.GetUtcNow()).Then(() => (Journal?)null), Meta(), ct);
            return driven.Error;
        }

        return id;
    }

    private static bool SameDeposit(TermDeposit deposit, OpenDepositCommand c) =>
        deposit.CustomerId == c.CustomerId && deposit.TenantId == c.TenantId && string.Equals(deposit.Currency, c.Currency, StringComparison.OrdinalIgnoreCase)
        && deposit.Principal == c.PrincipalMinor && deposit.TermDays == c.TermDays && deposit.RewardBasisPoints == c.RewardBasisPoints && deposit.Merchant == c.Merchant;

    /// <summary>
    /// Takes a deposit as far as it can go on its own: Opened to Funded to Active. Safe to call again after a crash. Each event carries the
    /// key of the request that drove it, which is how that request's answer finds the state it left.
    /// </summary>
    private async Task<Result> DriveAsync(Guid id, string key, CancellationToken ct)
    {
        var fund = await executor.ExecuteAsync(id, d =>
        {
            if (d.Status != TermDepositStatus.Opened)
            {
                return (Journal?)null;
            }

            var marked = d.MarkFunded(time.GetUtcNow());
            if (marked.IsFailure)
            {
                return marked.Error;
            }

            var lockIn = Books.LockPrincipal(d, time.GetUtcNow());
            return lockIn.IsFailure ? lockIn.Error : lockIn.Value;
        }, Meta(key), ct);
        if (fund.IsFailure)
        {
            return fund;
        }

        return await executor.ExecuteAsync(id, d =>
        {
            if (d.Status != TermDepositStatus.Funded)
            {
                return (Journal?)null;
            }

            var activated = d.Activate(time.GetUtcNow());
            return activated.IsFailure ? activated.Error : Books.PayReward(d, time.GetUtcNow());
        }, Meta(key), ct);
    }

    public async Task<Result<Unit>> HandleAsync(AdvanceDepositCommand c, CancellationToken ct)
    {
        var driven = await DriveAsync(c.DepositId, c.IdempotencyKey, ct);
        return driven.IsSuccess ? Unit.Value : driven.Error;
    }

    public async Task<Result<Unit>> HandleAsync(RedeemDepositCommand c, CancellationToken ct)
    {
        var booked = await BookedReleaseAsync(c.DepositId, ct);
        var result = await executor.ExecuteAsync(c.DepositId, d =>
        {
            var now = booked?.At ?? time.GetUtcNow();
            var early = booked is null ? !d.IsMature(now) : Books.ReleasedEarly(booked, d);
            var redeemed = d.Redeem(now, early);
            if (redeemed.IsFailure)
            {
                return redeemed.Error;
            }

            var release = Books.ReleasePrincipal(d, early, now);
            return release.IsFailure ? release.Error : release.Value;
        }, Meta(c.IdempotencyKey), ct);
        return Done(await effects.OrAppliedAsync(result, KeyedSteps.RedeemDeposit, c.DepositId, c.IdempotencyKey, ct));
    }

    /// <summary>
    /// The release a redemption that died before its event already posted. A retry rebuilds exactly those lines, at that time, instead of
    /// deciding early or mature again from the clock: once the term ends in between, a new decision would be other lines under the same
    /// reference, which the book refuses for good while the stream still says Active.
    /// </summary>
    private async Task<Journal?> BookedReleaseAsync(Guid id, CancellationToken ct) =>
        await deposits.LoadAsync(id, ct) is { Status: TermDepositStatus.Active or TermDepositStatus.Matured } deposit
            ? await journals.ByReferenceAsync(deposit.TenantId, Books.DepositReleaseReference(id), ct)
            : null;

    public async Task<Result<Unit>> HandleAsync(CancelDepositCommand c, CancellationToken ct)
    {
        var result = await executor.ExecuteAsync(c.DepositId, d =>
        {
            var funded = d.Status == TermDepositStatus.Funded;
            var cancelled = d.Cancel(time.GetUtcNow());
            if (cancelled.IsFailure)
            {
                return cancelled.Error;
            }

            if (!funded)
            {
                return (Journal?)null;
            }

            var refund = Books.RefundPrincipal(d, time.GetUtcNow());
            return refund.IsFailure ? refund.Error : refund.Value;
        }, Meta(c.IdempotencyKey), ct);
        return Done(await effects.OrAppliedAsync(result, KeyedSteps.CancelDeposit, c.DepositId, c.IdempotencyKey, ct));
    }

    private static Result<Unit> Done(Result result) => result.IsSuccess ? Unit.Value : result.Error;
}

public sealed class CardHandlers(
    LedgerExecutor<CardPayment> executor, IAggregateRepository<CardPayment, Guid> payments, IJournalStore journals, TenantCatalog tenants, TimeProvider time,
    KeyedEffects effects)
    : ICommandHandler<AuthorizeCardCommand, Guid>,
      ICommandHandler<CaptureCardCommand, Unit>,
      ICommandHandler<SettleCardCommand, Unit>,
      ICommandHandler<ReverseCardCommand, Unit>,
      ICommandHandler<RefundCardCommand, Unit>
{
    private static EventMetadata Meta(string? key = null) => new(CausationId: key);

    public async Task<Result<Guid>> HandleAsync(AuthorizeCardCommand c, CancellationToken ct)
    {
        if (tenants.Admit(c.TenantId, c.Currency) is { IsFailure: true } refused)
        {
            return refused.Error;
        }

        var id = c.PaymentId ?? DerivedId.For("card-payment", c.TenantId, c.IdempotencyKey);
        if (await payments.LoadAsync(id, ct) is { } known)
        {
            return SameAuthorization(known, c) ? id : LedgerErrors.KeyReused;
        }

        var now = time.GetUtcNow();
        var payment = CardPayment.Authorize(id, c.CustomerId, c.TenantId, c.Currency, c.AmountMinor, c.Merchant, now);
        if (payment.IsFailure)
        {
            return payment.Error;
        }

        var hold = Books.Hold(payment.Value, now);
        if (hold.IsFailure)
        {
            return hold.Error;
        }

        var created = await executor.CreateAsync(payment.Value, hold.Value, Meta(c.IdempotencyKey), ct);
        if (created.IsFailure && created.Error.Code == "aggregate.already_exists" && await payments.LoadAsync(id, ct) is { } raced)
        {
            return SameAuthorization(raced, c) ? id : LedgerErrors.KeyReused;
        }

        return created.IsSuccess ? id : created.Error;
    }

    private static bool SameAuthorization(CardPayment payment, AuthorizeCardCommand c) =>
        payment.CustomerId == c.CustomerId && payment.TenantId == c.TenantId && string.Equals(payment.Currency, c.Currency, StringComparison.OrdinalIgnoreCase)
        && payment.Authorized == c.AmountMinor && payment.Merchant == c.Merchant;

    /// <summary>
    /// Capture and reverse close the authorization under one reference in the book, so when they race only the first one moves money and the
    /// other is refused, even while another authorization of the same customer keeps the hold account above zero (see docs/LEDGER.md).
    /// </summary>
    public async Task<Result<Unit>> HandleAsync(CaptureCardCommand c, CancellationToken ct)
    {
        var walletAvailable = 0L;
        if (await payments.LoadAsync(c.PaymentId, ct) is { } known)
        {
            if (await AdoptLegacyCloseAsync(known, p => p.Status == CardPaymentStatus.Captured && p.Captured == c.AmountMinor, ct) is { } legacy)
            {
                return legacy;
            }

            if (c.OverCaptureBasisPoints > 0)
            {
                walletAvailable = await journals.BalanceAsync(AccountCode.Wallet(known.TenantId, known.CustomerId, known.Currency), ct);
            }
        }

        var posted = false;
        var result = await executor.ExecuteAsync(c.PaymentId, p =>
        {
            var captured = p.Capture(c.AmountMinor, time.GetUtcNow(), c.OverCaptureBasisPoints);
            if (captured.IsFailure)
            {
                return captured.Error;
            }

            var journal = Books.Capture(p, c.AmountMinor, walletAvailable, time.GetUtcNow());
            return journal.IsFailure ? journal.Error : journal.Value;
        }, Meta(c.IdempotencyKey), ct, () => posted = true);

        return await AfterCloseAsync(c.PaymentId, result, posted, KeyedSteps.CaptureCard(c.AmountMinor), c.IdempotencyKey, ct);
    }

    public async Task<Result<Unit>> HandleAsync(SettleCardCommand c, CancellationToken ct)
    {
        var result = await executor.ExecuteAsync(c.PaymentId, p =>
        {
            var settled = p.Settle(time.GetUtcNow());
            if (settled.IsFailure)
            {
                return settled.Error;
            }

            var journal = Books.Settle(p, time.GetUtcNow());
            return journal.IsFailure ? journal.Error : journal.Value;
        }, Meta(c.IdempotencyKey), ct);
        return Done(await effects.OrAppliedAsync(result, KeyedSteps.SettleCard, c.PaymentId, c.IdempotencyKey, ct));
    }

    public async Task<Result<Unit>> HandleAsync(ReverseCardCommand c, CancellationToken ct)
    {
        if (await payments.LoadAsync(c.PaymentId, ct) is { } known
            && await AdoptLegacyCloseAsync(known, p => p.Status == CardPaymentStatus.Reversed, ct) is { } legacy)
        {
            return legacy;
        }

        var posted = false;
        var result = await executor.ExecuteAsync(c.PaymentId, p =>
        {
            var reversed = p.Reverse(time.GetUtcNow());
            if (reversed.IsFailure)
            {
                return reversed.Error;
            }

            var journal = Books.Release(p, time.GetUtcNow());
            return journal.IsFailure ? journal.Error : journal.Value;
        }, Meta(c.IdempotencyKey), ct, () => posted = true);

        return await AfterCloseAsync(c.PaymentId, result, posted, KeyedSteps.ReverseCard, c.IdempotencyKey, ct);
    }

    public async Task<Result<Unit>> HandleAsync(RefundCardCommand c, CancellationToken ct)
    {
        var result = await executor.ExecuteAsync(c.PaymentId, p =>
        {
            var refunded = p.Refund(time.GetUtcNow());
            if (refunded.IsFailure)
            {
                return refunded.Error;
            }

            var journal = Books.Refund(p, time.GetUtcNow());
            return journal.IsFailure ? journal.Error : journal.Value;
        }, Meta(c.IdempotencyKey), ct);
        return Done(await effects.OrAppliedAsync(result, KeyedSteps.RefundCard, c.PaymentId, c.IdempotencyKey, ct));
    }

    private static Result<Unit> Done(Result result) => result.IsSuccess ? Unit.Value : result.Error;

    /// <summary>
    /// The book refused these lines because the other close got there first: its event is recorded from the book, in case the winner died
    /// before appending it, and the answer is that the payment was already closed. When the payment is already past this close and the
    /// stream holds the close this very key asked for, its money moved as asked and the answer is success: the event carries the key, or it
    /// was recorded by someone else from the journal this key posted, now or in an attempt that died before it answered.
    /// </summary>
    private async Task<Result<Unit>> AfterCloseAsync(Guid id, Result result, bool posted, KeyedStep close, string key, CancellationToken ct)
    {
        if (result.IsSuccess)
        {
            return Unit.Value;
        }

        if (result.Error.Code == LedgerErrors.ReferenceReused.Code)
        {
            if (await payments.LoadAsync(id, ct) is { } payment)
            {
                await AdoptCloseAsync(payment, [Books.CardCloseReference(id)], ct);
            }

            return CardErrors.AlreadyClosed;
        }

        if (result.Error.Code == "card.wrong_state" && await effects.AppliedAsync(close, id, key, ct, posted))
        {
            return Unit.Value;
        }

        return result.Error;
    }

    /// <summary>A payment closed in the book under the old capture or reverse reference, whose event never landed, is recorded from the book before anything else can close it again.</summary>
    private async Task<Result<Unit>?> AdoptLegacyCloseAsync(CardPayment payment, Func<CardPayment, bool> asRequested, CancellationToken ct)
    {
        if (payment.Status != CardPaymentStatus.Authorized || !await AdoptCloseAsync(payment, Books.LegacyCardCloseReferences(payment.Id), ct))
        {
            return null;
        }

        return await payments.LoadAsync(payment.Id, ct) is { } adopted && asRequested(adopted) ? Unit.Value : CardErrors.AlreadyClosed;
    }

    private async Task<bool> AdoptCloseAsync(CardPayment payment, IEnumerable<string> references, CancellationToken ct)
    {
        if (payment.Status != CardPaymentStatus.Authorized)
        {
            return false;
        }

        Journal? close = null;
        foreach (var reference in references)
        {
            close ??= await journals.ByReferenceAsync(payment.TenantId, reference, ct);
        }

        if (close is null)
        {
            return false;
        }

        var captured = Books.CapturedBy(close, payment);
        var recorded = await executor.ExecuteAsync(payment.Id, p =>
        {
            if (p.Status != CardPaymentStatus.Authorized)
            {
                return CardErrors.WrongState(p.Status, "adopt");
            }

            var step = captured > 0 ? p.Capture(captured, close.At, CardPolicy.NetworkOverCaptureBasisPoints) : p.Reverse(close.At);
            return step.IsFailure ? step.Error : (Journal?)null;
        }, Meta(), ct);
        return recorded.IsSuccess;
    }
}

internal static class ResultThen
{
    public static Result<Journal?> Then(this Result result, Func<Journal?> next) => result.IsFailure ? result.Error : next();
}
