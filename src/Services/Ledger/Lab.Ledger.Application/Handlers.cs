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

public sealed class DepositHandlers(LedgerExecutor<TermDeposit> executor, TenantCatalog tenants, TimeProvider time)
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

        var deposit = TermDeposit.Open(Guid.CreateVersion7(), c.CustomerId, c.TenantId, c.Currency, c.PrincipalMinor, c.TermDays, c.RewardBasisPoints, c.Merchant, time.GetUtcNow());
        if (deposit.IsFailure)
        {
            return deposit.Error;
        }

        var created = await executor.CreateAsync(deposit.Value, null, Meta(c.IdempotencyKey), ct);
        if (created.IsFailure)
        {
            return created.Error;
        }

        var driven = await DriveAsync(deposit.Value.Id, ct);
        if (driven.IsFailure)
        {
            await executor.ExecuteAsync(deposit.Value.Id, d => d.Cancel(time.GetUtcNow()).Then(() => (Journal?)null), Meta(), ct);
            return driven.Error;
        }

        return deposit.Value.Id;
    }

    /// <summary>Takes a deposit as far as it can go on its own: Opened to Funded to Active. Safe to call again after a crash.</summary>
    private async Task<Result> DriveAsync(Guid id, CancellationToken ct)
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
        }, Meta(), ct);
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
        }, Meta(), ct);
    }

    public async Task<Result<Unit>> HandleAsync(AdvanceDepositCommand c, CancellationToken ct)
    {
        var driven = await DriveAsync(c.DepositId, ct);
        return driven.IsSuccess ? Unit.Value : driven.Error;
    }

    public async Task<Result<Unit>> HandleAsync(RedeemDepositCommand c, CancellationToken ct)
    {
        var result = await executor.ExecuteAsync(c.DepositId, d =>
        {
            var now = time.GetUtcNow();
            var early = !d.IsMature(now);
            var redeemed = d.Redeem(now);
            if (redeemed.IsFailure)
            {
                return redeemed.Error;
            }

            var release = Books.ReleasePrincipal(d, early, now);
            return release.IsFailure ? release.Error : release.Value;
        }, Meta(), ct);
        return result.IsSuccess ? Unit.Value : result.Error;
    }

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
        }, Meta(), ct);
        return result.IsSuccess ? Unit.Value : result.Error;
    }
}

public sealed class CardHandlers(
    LedgerExecutor<CardPayment> executor, IAggregateRepository<CardPayment, Guid> payments, IJournalStore journals, TenantCatalog tenants, TimeProvider time)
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

        var now = time.GetUtcNow();
        var payment = CardPayment.Authorize(c.PaymentId ?? Guid.CreateVersion7(), c.CustomerId, c.TenantId, c.Currency, c.AmountMinor, c.Merchant, now);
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
        return created.IsSuccess ? payment.Value.Id : created.Error;
    }

    public async Task<Result<Unit>> HandleAsync(CaptureCardCommand c, CancellationToken ct)
    {
        var walletAvailable = 0L;
        if (c.OverCaptureBasisPoints > 0 && await payments.LoadAsync(c.PaymentId, ct) is { } known)
        {
            walletAvailable = await journals.BalanceAsync(AccountCode.Wallet(known.TenantId, known.CustomerId, known.Currency), ct);
        }

        return Done(await executor.ExecuteAsync(c.PaymentId, p =>
        {
            var captured = p.Capture(c.AmountMinor, time.GetUtcNow(), c.OverCaptureBasisPoints);
            if (captured.IsFailure)
            {
                return captured.Error;
            }

            var journal = Books.Capture(p, c.AmountMinor, walletAvailable, time.GetUtcNow());
            return journal.IsFailure ? journal.Error : journal.Value;
        }, Meta(), ct));
    }

    public async Task<Result<Unit>> HandleAsync(SettleCardCommand c, CancellationToken ct) =>
        Done(await executor.ExecuteAsync(c.PaymentId, p =>
        {
            var settled = p.Settle(time.GetUtcNow());
            if (settled.IsFailure)
            {
                return settled.Error;
            }

            var journal = Books.Settle(p, time.GetUtcNow());
            return journal.IsFailure ? journal.Error : journal.Value;
        }, Meta(), ct));

    public async Task<Result<Unit>> HandleAsync(ReverseCardCommand c, CancellationToken ct) =>
        Done(await executor.ExecuteAsync(c.PaymentId, p =>
        {
            var reversed = p.Reverse(time.GetUtcNow());
            if (reversed.IsFailure)
            {
                return reversed.Error;
            }

            var journal = Books.Release(p, time.GetUtcNow());
            return journal.IsFailure ? journal.Error : journal.Value;
        }, Meta(), ct));

    public async Task<Result<Unit>> HandleAsync(RefundCardCommand c, CancellationToken ct) =>
        Done(await executor.ExecuteAsync(c.PaymentId, p =>
        {
            var refunded = p.Refund(time.GetUtcNow());
            if (refunded.IsFailure)
            {
                return refunded.Error;
            }

            var journal = Books.Refund(p, time.GetUtcNow());
            return journal.IsFailure ? journal.Error : journal.Value;
        }, Meta(), ct));

    private static Result<Unit> Done(Result result) => result.IsSuccess ? Unit.Value : result.Error;
}

internal static class ResultThen
{
    public static Result<Journal?> Then(this Result result, Func<Journal?> next) => result.IsFailure ? result.Error : next();
}
