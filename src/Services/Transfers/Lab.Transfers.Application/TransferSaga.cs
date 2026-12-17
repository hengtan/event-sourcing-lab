using Lab.Sagas;
using Lab.SharedKernel;

namespace Lab.Transfers.Application;

/// <summary>
/// Owner is the caller that started the transfer (the token subject). Only that caller, a service of the same tenant or a platform service may
/// read the transfer back. It is null on transfers stored before the field existed; their owner is then the one on the receipt. Currency is the
/// source account's, read when the transfer starts, so the money at risk of a stuck transfer can be counted in minor units; it is null on
/// transfers stored before the field existed.
/// </summary>
public sealed record TransferContext(
    Guid TransferId, Guid FromAccountId, Guid ToAccountId, decimal Amount, string TenantId = "default", string? Owner = null, string? Currency = null)
{
    public void Trace() =>
        LabTelemetry.Tags(
            ("transfer.id", TransferId.ToString()),
            ("transfer.from", FromAccountId.ToString()),
            ("transfer.to", ToAccountId.ToString()),
            ("transfer.amount", (double)Amount),
            ("tenant.id", TenantId));
}

/// <summary>Port to the Accounts service. Every call carries a reference, so it is idempotent on the other side.</summary>
public interface IAccountsGateway
{
    Task<Result> DebitAsync(Guid accountId, Guid destinationAccountId, decimal amount, string reference, CancellationToken ct);

    Task<Result> CreditAsync(Guid accountId, decimal amount, string reference, CancellationToken ct, Guid? counterpartyAccountId = null);
}

/// <summary>Reads what Transfers needs to know about an account without moving money: today, its currency. A missing account is a NotFound result.</summary>
public interface IAccountDirectory
{
    Task<Result<string>> CurrencyOfAsync(Guid accountId, CancellationToken ct);
}

public interface ITransferNotifier
{
    Task<Result> NotifyAsync(TransferContext transfer, string reference, CancellationToken ct);
}

/// <summary>Compensable: money leaves the source. Undone by a refund if the credit fails.</summary>
public sealed class DebitSourceStep(IAccountsGateway accounts) : SagaStep<TransferContext>
{
    public override string Name => "debit-source";
    public override StepKind Kind => StepKind.Compensable;

    public override Task<Result> ExecuteAsync(TransferContext c, SagaStepContext step, CancellationToken ct)
    {
        c.Trace();
        using var tenant = TenantContext.Begin(c.TenantId);
        return accounts.DebitAsync(c.FromAccountId, c.ToAccountId, c.Amount, $"{step.IdempotencyKey}:debit", ct);
    }

    public override async Task CompensateAsync(TransferContext c, SagaStepContext step, CancellationToken ct)
    {
        c.Trace();
        using var tenant = TenantContext.Begin(c.TenantId);
        var refund = await accounts.CreditAsync(c.FromAccountId, c.Amount, $"{step.IdempotencyKey}:refund", ct);
        if (refund.IsFailure)
        {
            throw new InvalidOperationException(refund.Error.Message);
        }
    }
}

/// <summary>Pivot: once the destination is credited there is no way back.</summary>
public sealed class CreditDestinationStep(IAccountsGateway accounts) : SagaStep<TransferContext>
{
    public override string Name => "credit-destination";
    public override StepKind Kind => StepKind.Pivot;

    public override Task<Result> ExecuteAsync(TransferContext c, SagaStepContext step, CancellationToken ct)
    {
        c.Trace();
        using var tenant = TenantContext.Begin(c.TenantId);
        return accounts.CreditAsync(c.ToAccountId, c.Amount, $"{step.IdempotencyKey}:credit", ct, c.FromAccountId);
    }
}

/// <summary>Retryable: a failed notification never undoes a completed transfer.</summary>
public sealed class NotifyParticipantsStep(ITransferNotifier notifier) : SagaStep<TransferContext>
{
    public override string Name => "notify-participants";
    public override StepKind Kind => StepKind.Retryable;

    public override Task<Result> ExecuteAsync(TransferContext c, SagaStepContext step, CancellationToken ct)
    {
        c.Trace();
        return notifier.NotifyAsync(c, step.IdempotencyKey, ct);
    }
}

public static class TransferSaga
{
    public const string Name = "transfer";

    public static SagaDefinition<TransferContext> Define(IAccountsGateway accounts, ITransferNotifier notifier) =>
        SagaDefinition<TransferContext>.Create(
            Name,
            new DebitSourceStep(accounts),
            new CreditDestinationStep(accounts),
            new NotifyParticipantsStep(notifier));
}
