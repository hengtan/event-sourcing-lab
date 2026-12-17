using Lab.Application;
using Lab.Banking;
using Lab.EventSourcing;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Lab.Tenancy;

namespace Lab.Ledger.Application;

public sealed class PayoutHandlers(
    LedgerExecutor<Payout> executor, IAggregateRepository<Payout, Guid> payouts, IBankingProviderRegistry banks, TenantCatalog tenants, OpsService ops, TimeProvider time)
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

        var id = DerivedId.For("payout", c.TenantId, c.IdempotencyKey);
        if (await payouts.LoadAsync(id, ct) is { } known)
        {
            return await ResumeAsync(known, c, ct);
        }

        var now = time.GetUtcNow();
        var payout = Payout.Request(id, c.CustomerId, c.TenantId, c.Currency, c.AmountMinor, c.Destination, now);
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
            return created.Error.Code == "aggregate.already_exists" && await payouts.LoadAsync(id, ct) is { } raced
                ? await ResumeAsync(raced, c, ct)
                : created.Error;
        }

        await SubmitAsync(id, c.IdempotencyKey, ct);
        return id;
    }

    /// <summary>The payout id comes from the tenant and the key, so a retry after a restart finds the payout the first attempt created and only sends it if that attempt did not.</summary>
    private async Task<Result<Guid>> ResumeAsync(Payout known, RequestPayoutCommand c, CancellationToken ct)
    {
        var same = known.CustomerId == c.CustomerId && known.TenantId == c.TenantId && string.Equals(known.Currency, c.Currency, StringComparison.OrdinalIgnoreCase)
            && known.Amount == c.AmountMinor && known.Destination == c.Destination;
        if (!same)
        {
            return LedgerErrors.KeyReused;
        }

        await SubmitAsync(known.Id, c.IdempotencyKey, ct);
        return known.Id;
    }

    public async Task<Result<Unit>> HandleAsync(AdvancePayoutCommand c, CancellationToken ct)
    {
        var result = await SubmitAsync(c.PayoutId, c.IdempotencyKey, ct);
        return result.IsSuccess ? Unit.Value : result.Error;
    }

    /// <summary>
    /// Applies a signed bank webhook. Anything that cannot be applied as a definite outcome (an unknown type, a different amount, a contradiction,
    /// the wrong bank) moves no money and opens an ops item, so acknowledging it to the bank never means forgetting it.
    /// </summary>
    public async Task<Result<Unit>> HandleAsync(ApplyBankEventCommand c, CancellationToken ct)
    {
        if (!Guid.TryParseExact(c.Reference, "N", out var id) || await payouts.LoadAsync(id, ct) is not { } payout)
        {
            LabMetrics.ExternalOutcomeUnknown("bank_webhook", "unknown_reference");
            return PayoutErrors.UnknownReference;
        }

        if (c.Provider is not null && !string.Equals(Route(payout.TenantId)?.ProviderName, c.Provider, StringComparison.OrdinalIgnoreCase))
        {
            return await UnappliedAsync(payout, c, BankRouteErrors.WrongBank, ct);
        }

        if (payout.Amount != c.AmountMinor || !string.Equals(payout.Currency, c.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return await UnappliedAsync(payout, c, PayoutErrors.AmountMismatch, ct);
        }

        var result = c.Type switch
        {
            BankEventTypes.Created => await MarkSubmittedAsync(id, c.TransferId, null, ct),
            BankEventTypes.Settled => await SettleAsync(id, null, ct),
            BankEventTypes.Failed => await FailAsync(id, "bank.failed", null, ct),
            _ => PayoutErrors.UnknownEventType,
        };
        if (result.IsSuccess)
        {
            await ops.ConvergeAsync(payout.TenantId, BankOpsKinds.OutcomeUnknown, c.Reference, ct);
            return Unit.Value;
        }

        return result.Error.Code is "aggregate.concurrency" or "idempotency.in_progress"
            ? result.Error
            : await UnappliedAsync(payout, c, result.Error, ct);
    }

    /// <summary>
    /// Sends a requested payout to the bank. Safe to call again at any time: the reference is the bank's idempotency key. Each event carries
    /// the key of the request that drove it, which is how that request's answer finds the state it left.
    /// </summary>
    private async Task<Result> SubmitAsync(Guid id, string key, CancellationToken ct)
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

        var request = new BankTransferRequest(id.ToString("N"), payout.TenantId, payout.Currency, payout.Amount, payout.Destination);
        BankTransfer transfer;
        try
        {
            transfer = await route.Provider.CreateTransferAsync(request, ct);
        }
        catch (BankRejectedException rejected)
        {
            await ops.ConvergeAsync(payout.TenantId, BankOpsKinds.OutcomeUnknown, request.Reference, ct);
            return await FailAsync(id, rejected.Code, key, ct);
        }
        catch (BankUnavailableException unavailable)
        {
            await OutcomeUnknownAsync(payout, request.Reference, "unavailable", unavailable.Message, ct);
            return PayoutErrors.BankUnavailable;
        }
        catch (BankOutcomeUnknownException unknown)
        {
            await OutcomeUnknownAsync(payout, request.Reference, unknown.Reason, unknown.Message, ct);
            return PayoutErrors.OutcomeUnknown;
        }

        if (Mismatch(request, transfer) is { } reason)
        {
            await OutcomeUnknownAsync(payout, request.Reference, reason.Reason, reason.Detail, ct);
            return PayoutErrors.OutcomeUnknown;
        }

        var submitted = await MarkSubmittedAsync(id, transfer.TransferId, key, ct);
        if (submitted.IsFailure)
        {
            return submitted;
        }

        await ops.ConvergeAsync(payout.TenantId, BankOpsKinds.OutcomeUnknown, request.Reference, ct);
        return transfer.Status switch
        {
            BankTransferStatus.Settled => await SettleAsync(id, key, ct),
            BankTransferStatus.Failed => await FailAsync(id, "bank.failed", key, ct),
            _ => Result.Success(),
        };
    }

    /// <summary>A success that is not about what we sent, or carries a status we do not know, is not a success. Every adapter is held to it here.</summary>
    private static (string Reason, string Detail)? Mismatch(BankTransferRequest request, BankTransfer? transfer)
    {
        if (transfer is null || string.IsNullOrWhiteSpace(transfer.TransferId))
        {
            return (BankOutcomeUnknownException.UnreadableBody, "The bank answered without a transfer id.");
        }

        if (!Enum.IsDefined(transfer.Status))
        {
            return (BankOutcomeUnknownException.UnknownStatus, $"The bank answered an unknown transfer status '{(int)transfer.Status}'.");
        }

        if (!string.Equals(transfer.Reference, request.Reference, StringComparison.Ordinal)
            || transfer.AmountMinor != request.AmountMinor
            || !string.Equals(transfer.Currency, request.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return (BankOutcomeUnknownException.MismatchedBody, $"The bank answered transfer {transfer.TransferId} for {transfer.AmountMinor} {transfer.Currency}, which is not the transfer we sent.");
        }

        return null;
    }

    private async Task OutcomeUnknownAsync(Payout payout, string reference, string reason, string detail, CancellationToken ct)
    {
        LabMetrics.ExternalOutcomeUnknown("bank", reason);
        await ops.DetectAsync(payout.TenantId, BankOpsKinds.OutcomeUnknown, reference,
            $"Payout {reference} for {payout.Amount} {payout.Currency}: {detail} The money stays held until the bank or a person settles it.", ct);
    }

    private async Task<Result<Unit>> UnappliedAsync(Payout payout, ApplyBankEventCommand c, Error why, CancellationToken ct)
    {
        LabMetrics.ExternalOutcomeUnknown("bank_webhook", why == PayoutErrors.UnknownEventType ? "unknown_event" : "unapplied");
        await ops.DetectAsync(payout.TenantId, BankOpsKinds.EventUnapplied, $"{c.Reference}:{c.Type}",
            $"A signed '{c.Type}' event for {c.AmountMinor} {c.Currency} was not applied ({why.Code}). No money moved.", ct);
        return why;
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

    private Task<Result> MarkSubmittedAsync(Guid id, string transferId, string? key, CancellationToken ct) =>
        executor.ExecuteAsync(id, p => p.MarkSubmitted(transferId, time.GetUtcNow()).Then(() => (Journal?)null), Meta(key), ct);

    private Task<Result> SettleAsync(Guid id, string? key, CancellationToken ct) =>
        executor.ExecuteAsync(id, p =>
        {
            var settled = p.Settle(time.GetUtcNow());
            if (settled.IsFailure)
            {
                return settled.Error;
            }

            var journal = Books.SettlePayout(p, time.GetUtcNow());
            return journal.IsFailure ? journal.Error : journal.Value;
        }, Meta(key), ct);

    private Task<Result> FailAsync(Guid id, string reason, string? key, CancellationToken ct) =>
        executor.ExecuteAsync(id, p =>
        {
            var failed = p.Fail(reason, time.GetUtcNow());
            if (failed.IsFailure)
            {
                return failed.Error;
            }

            var journal = Books.ReleasePayout(p, time.GetUtcNow());
            return journal.IsFailure ? journal.Error : journal.Value;
        }, Meta(key), ct);
}

public static class BankRouteErrors
{
    public static readonly Error NotConfigured = Error.BusinessRule(
        "payout.bank_not_configured", "No bank is configured for this tenant, so nothing was sent to any bank.");

    public static readonly Error WrongBank = Error.Forbidden(
        "payout.wrong_bank", "This bank is not the bank of the payout's tenant. The event was not applied.");
}
