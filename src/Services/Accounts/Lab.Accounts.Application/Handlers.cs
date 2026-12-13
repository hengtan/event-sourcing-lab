using Lab.Accounts.Domain;
using Lab.Application;
using Lab.EventSourcing;
using Lab.SharedKernel;

namespace Lab.Accounts.Application;

public sealed class OpenAccountHandler(AggregateExecutor<Account, Guid> executor, TimeProvider time)
    : ICommandHandler<OpenAccountCommand, Guid>
{
    public async Task<Result<Guid>> HandleAsync(OpenAccountCommand command, CancellationToken ct)
    {
        var account = Account.Open(Guid.CreateVersion7(), command.HolderId, command.Currency, time.GetUtcNow(), command.TenantId);
        if (account.IsFailure)
        {
            return account.Error;
        }

        var saved = await executor.CreateAsync(account.Value, new EventMetadata(CausationId: command.IdempotencyKey), ct);
        return saved.IsSuccess ? account.Value.Id : saved.Error;
    }
}

public sealed class DepositHandler(AggregateExecutor<Account, Guid> executor, TimeProvider time)
    : ICommandHandler<DepositCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(DepositCommand command, CancellationToken ct)
    {
        var result = await executor.ExecuteAsync(
            command.AccountId,
            account => account.Deposit(command.Amount, time.GetUtcNow(), command.Reference, command.CounterpartyAccountId),
            new EventMetadata(CausationId: command.IdempotencyKey),
            ct,
            [("command", "deposit"), ("command.amount", (double)command.Amount)]);
        return result.IsSuccess ? Unit.Value : result.Error;
    }
}

public sealed class WithdrawHandler(AggregateExecutor<Account, Guid> executor, TimeProvider time)
    : ICommandHandler<WithdrawCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(WithdrawCommand command, CancellationToken ct)
    {
        var result = await executor.ExecuteAsync(
            command.AccountId,
            account => account.Withdraw(command.Amount, time.GetUtcNow(), command.Reference),
            new EventMetadata(CausationId: command.IdempotencyKey),
            ct,
            [("command", "withdraw"), ("command.amount", (double)command.Amount)]);
        return result.IsSuccess ? Unit.Value : result.Error;
    }
}

public sealed class AuthorizeCardPurchaseHandler(AggregateExecutor<Account, Guid> executor, TimeProvider time)
    : ICommandHandler<AuthorizeCardPurchaseCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(AuthorizeCardPurchaseCommand command, CancellationToken ct)
    {
        var result = await executor.ExecuteAsync(
            command.AccountId,
            account => account.AuthorizeCardPurchase(command.Amount, command.Merchant, time.GetUtcNow(), command.Reference),
            new EventMetadata(CausationId: command.IdempotencyKey),
            ct,
            [("command", "card-purchase"), ("command.amount", (double)command.Amount), ("command.merchant", command.Merchant)]);
        return result.IsSuccess ? Unit.Value : result.Error;
    }
}

/// <summary>A destination in another tenant, or one that does not exist, is not inspected here: the credit step fails on it and the saga refunds.</summary>
public sealed class TransferOutHandler(AggregateExecutor<Account, Guid> executor, IAggregateRepository<Account, Guid> accounts, TimeProvider time)
    : ICommandHandler<TransferOutCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(TransferOutCommand command, CancellationToken ct)
    {
        var destination = await accounts.LoadAsync(command.DestinationAccountId, ct);
        var result = await executor.ExecuteAsync(
            command.AccountId,
            account => account.TransferOut(
                command.DestinationAccountId, command.Amount, time.GetUtcNow(), command.Reference,
                destination is not null && destination.TenantId == account.TenantId ? destination.Currency : null),
            new EventMetadata(CausationId: command.Reference),
            ct,
            [("command", "transfer-out"), ("command.amount", (double)command.Amount), ("command.destination", command.DestinationAccountId.ToString())]);
        return result.IsSuccess ? Unit.Value : result.Error;
    }
}
