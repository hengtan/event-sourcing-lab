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

/// <summary>
/// The id of the event a keyed write raises. Every attempt with the same key on the same account derives the same id, so an attempt whose
/// key was never completed (the process died after the append) finds its own event in the aggregate and does nothing the second time.
/// </summary>
public static class KeyedEventIds
{
    public static Guid For(Guid accountId, string operation, string idempotencyKey) =>
        DerivedId.For(operation, StreamId.For(ServiceCollectionExtensions.StreamCategory, accountId).Value, idempotencyKey);
}

/// <summary>
/// An ordinary account takes the credit on its own stream. A hot one routes it to a shard chosen by the credit's token; the primary is read
/// only to learn that it is hot (remembered after the first time) and to keep a no-op a reference or a derived event id it already holds.
/// </summary>
public sealed class DepositHandler(
    AggregateExecutor<Account, Guid> executor, TimeProvider time, HotAccounts? hot = null, HotAccountDirectory? directory = null)
    : ICommandHandler<DepositCommand, Unit>
{
    private static readonly Error RouteToShard = Error.Failure("account.route_to_shard", "The account is hot.");

    public async Task<Result<Unit>> HandleAsync(DepositCommand command, CancellationToken ct)
    {
        var metadata = new EventMetadata(CausationId: command.IdempotencyKey);
        var eventId = KeyedEventIds.For(command.AccountId, "deposit", command.IdempotencyKey);
        var shards = directory?.ShardsOf(command.AccountId);
        if (shards is null)
        {
            var result = await executor.ExecuteAsync(
                command.AccountId,
                account =>
                {
                    if (!account.IsHot || hot is null)
                    {
                        return account.Deposit(command.Amount, time.GetUtcNow(), command.Reference, command.CounterpartyAccountId, eventId);
                    }

                    directory?.Remember(account.Id, account.HotShards);
                    shards = account.HotShards;
                    return account.HasReference(command.Reference) || account.HasKeyedEvent(eventId) ? Result.Success() : RouteToShard;
                },
                metadata,
                ct,
                [("command", "deposit"), ("command.amount", (double)command.Amount)]);
            if (result.IsFailure && ReferenceEquals(result.Error, RouteToShard))
            {
                return await CreditShardAsync(command, shards!.Value, metadata, ct);
            }

            return result.IsSuccess ? Unit.Value : result.Error;
        }

        if (command.Reference is not null && await hot!.PrimaryHoldsReferenceAsync(command.AccountId, command.Reference, ct))
        {
            return Unit.Value;
        }

        return await CreditShardAsync(command, shards.Value, metadata, ct);
    }

    private async Task<Result<Unit>> CreditShardAsync(DepositCommand command, int shards, EventMetadata metadata, CancellationToken ct)
    {
        var credited = await hot!.CreditAsync(
            command.AccountId, shards, command.Amount, HotShardRouter.TokenOf(command.Reference, command.IdempotencyKey),
            command.Reference, command.CounterpartyAccountId, metadata, ct);
        return credited.IsSuccess ? Unit.Value : credited.Error;
    }
}

public sealed class WithdrawHandler(AggregateExecutor<Account, Guid> executor, TimeProvider time, HotAccounts? hot = null)
    : ICommandHandler<WithdrawCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(WithdrawCommand command, CancellationToken ct)
    {
        var result = await HotAccounts.DebitAsync(hot, command.AccountId, () => executor.ExecuteAsync(
            command.AccountId,
            account => account.Withdraw(command.Amount, time.GetUtcNow(), command.Reference, KeyedEventIds.For(command.AccountId, "withdraw", command.IdempotencyKey)),
            new EventMetadata(CausationId: command.IdempotencyKey),
            ct,
            [("command", "withdraw"), ("command.amount", (double)command.Amount)]), ct);
        return result.IsSuccess ? Unit.Value : result.Error;
    }
}

public sealed class AuthorizeCardPurchaseHandler(AggregateExecutor<Account, Guid> executor, TimeProvider time, HotAccounts? hot = null)
    : ICommandHandler<AuthorizeCardPurchaseCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(AuthorizeCardPurchaseCommand command, CancellationToken ct)
    {
        var result = await HotAccounts.DebitAsync(hot, command.AccountId, () => executor.ExecuteAsync(
            command.AccountId,
            account => account.AuthorizeCardPurchase(
                command.Amount, command.Merchant, time.GetUtcNow(), command.Reference, KeyedEventIds.For(command.AccountId, "card-purchase", command.IdempotencyKey)),
            new EventMetadata(CausationId: command.IdempotencyKey),
            ct,
            [("command", "card-purchase"), ("command.amount", (double)command.Amount), ("command.merchant", command.Merchant)]), ct);
        return result.IsSuccess ? Unit.Value : result.Error;
    }
}

/// <summary>A destination in another tenant, or one that does not exist, is not inspected here: the credit step fails on it and the saga refunds.</summary>
public sealed class TransferOutHandler(
    AggregateExecutor<Account, Guid> executor, IAggregateRepository<Account, Guid> accounts, TimeProvider time, HotAccounts? hot = null)
    : ICommandHandler<TransferOutCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(TransferOutCommand command, CancellationToken ct)
    {
        var destination = await accounts.LoadAsync(command.DestinationAccountId, ct);
        var result = await HotAccounts.DebitAsync(hot, command.AccountId, () => executor.ExecuteAsync(
            command.AccountId,
            account => account.TransferOut(
                command.DestinationAccountId, command.Amount, time.GetUtcNow(), command.Reference,
                destination is not null && destination.TenantId == account.TenantId ? destination.Currency : null,
                KeyedEventIds.For(command.AccountId, "transfer-out", command.IdempotencyKey)),
            new EventMetadata(CausationId: command.Reference),
            ct,
            [("command", "transfer-out"), ("command.amount", (double)command.Amount), ("command.destination", command.DestinationAccountId.ToString())]), ct);
        return result.IsSuccess ? Unit.Value : result.Error;
    }
}
