using Lab.Application;
using Lab.Banking;
using Lab.EventSourcing;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Lab.Tenancy;

namespace Lab.Ledger.Application;

public sealed class PayoutHandlers(LedgerExecutor<Payout> executor, IAggregateRepository<Payout, Guid> payouts, IBankingProviderRegistry banks, TenantCatalog tenants, TimeProvider time)
    : ICommandHandler<RequestPayoutCommand, Guid>,
      ICommandHandler<AdvancePayoutCommand, Unit>,
      ICommandHandler<ApplyBankEventCommand, Unit>
{
    private static EventMetadata Meta(string? key = null) => new(CausationId: key);

    public async Task<Result<Guid>> HandleAsync(RequestPayoutCommand c, CancellationToken ct)
    {
        if (tenants.Admit(c.TenantId, c.Currency) is { IsFailure: true } refused)
        {
            return refused.Error;
        }

        if (Route(c.TenantId) is null)
        {
            return BankRouteErrors.NotConfigured;
        }

        var now = time.GetUtcNow();
        var payout = Payout.Request(Guid.CreateVersion7(), c.CustomerId, c.TenantId, c.Currency, c.AmountMinor, c.Destination, now);
        if (payout.IsFailure)
        {
            return payout.Error;
        }

        var hold = Books.HoldPayout(payout.Value, now);
        if (hold.IsFailure)
        {
            return hold.Error;
        }

        var created = await executor.CreateAsync(payout.Value, hold.Value, Meta(c.IdempotencyKey), ct);
        if (created.IsFailure)
        {
            return created.Error;
        }

        await SubmitAsync(payout.Value.Id, ct);
        return payout.Value.Id;
    }

    public async Task<Result<Unit>> HandleAsync(AdvancePayoutCommand c, CancellationToken ct)
    {
        var result = await SubmitAsync(c.PayoutId, ct);
        return result.IsSuccess ? Unit.Value : result.Error;
    }

    public async Task<Result<Unit>> HandleAsync(ApplyBankEventCommand c, CancellationToken ct)
    {
        if (!Guid.TryParseExact(c.Reference, "N", out var id) || await payouts.LoadAsync(id, ct) is not { } payout)
        {
            return PayoutErrors.UnknownReference;
        }

        if (c.Provider is not null && !string.Equals(Route(payout.TenantId)?.ProviderName, c.Provider, StringComparison.OrdinalIgnoreCase))
        {
            return BankRouteErrors.WrongBank;
        }

        if (payout.Amount != c.AmountMinor || !string.Equals(payout.Currency, c.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return PayoutErrors.AmountMismatch;
        }

        var result = c.Type switch
        {
            BankEventTypes.Created => await MarkSubmittedAsync(id, c.TransferId, ct),
            BankEventTypes.Settled => await SettleAsync(id, ct),
            BankEventTypes.Failed => await FailAsync(id, "bank.failed", ct),
            _ => Result.Success(),
        };
        return result.IsSuccess ? Unit.Value : result.Error;
    }

    /// <summary>Sends a requested payout to the bank. Safe to call again at any time: the reference is the bank's idempotency key.</summary>
    private async Task<Result> SubmitAsync(Guid id, CancellationToken ct)
    {
        if (await payouts.LoadAsync(id, ct) is not { } payout)
        {
            return Error.NotFound("aggregate.not_found", $"Payout '{id}' was not found.");
        }

        if (payout.Status != PayoutStatus.Requested)
        {
            return Result.Success();
        }

        if (Route(payout.TenantId) is not { } route)
        {
            return BankRouteErrors.NotConfigured;
        }

        BankTransfer transfer;
        try
        {
            transfer = await route.Provider.CreateTransferAsync(new BankTransferRequest(id.ToString("N"), payout.TenantId, payout.Currency, payout.Amount, payout.Destination), ct);
        }
        catch (BankRejectedException rejected)
        {
            return await FailAsync(id, rejected.Code, ct);
        }
        catch (BankUnavailableException)
        {
            return PayoutErrors.BankUnavailable;
        }

        var submitted = await MarkSubmittedAsync(id, transfer.TransferId, ct);
        if (submitted.IsFailure)
        {
            return submitted;
        }

        return transfer.Status switch
        {
            BankTransferStatus.Settled => await SettleAsync(id, ct),
            BankTransferStatus.Failed => await FailAsync(id, "bank.failed", ct),
            _ => Result.Success(),
        };
    }

    private BankRoute? Route(string tenantId)
    {
        try
        {
            return banks.For(tenantId);
        }
        catch (BankNotConfiguredException)
        {
            return null;
        }
    }

    private Task<Result> MarkSubmittedAsync(Guid id, string transferId, CancellationToken ct) =>
        executor.ExecuteAsync(id, p => p.MarkSubmitted(transferId, time.GetUtcNow()).Then(() => (Journal?)null), Meta(), ct);

    private Task<Result> SettleAsync(Guid id, CancellationToken ct) =>
        executor.ExecuteAsync(id, p =>
        {
            var settled = p.Settle(time.GetUtcNow());
            if (settled.IsFailure)
            {
                return settled.Error;
            }

            var journal = Books.SettlePayout(p, time.GetUtcNow());
            return journal.IsFailure ? journal.Error : journal.Value;
        }, Meta(), ct);

    private Task<Result> FailAsync(Guid id, string reason, CancellationToken ct) =>
        executor.ExecuteAsync(id, p =>
        {
            var failed = p.Fail(reason, time.GetUtcNow());
            if (failed.IsFailure)
            {
                return failed.Error;
            }

            var journal = Books.ReleasePayout(p, time.GetUtcNow());
            return journal.IsFailure ? journal.Error : journal.Value;
        }, Meta(), ct);
}

public static class BankRouteErrors
{
    public static readonly Error NotConfigured = Error.BusinessRule(
        "payout.bank_not_configured", "No bank is configured for this tenant, so nothing was sent to any bank.");

    public static readonly Error WrongBank = Error.Forbidden(
        "payout.wrong_bank", "This bank is not the bank of the payout's tenant. The event was not applied.");
}
