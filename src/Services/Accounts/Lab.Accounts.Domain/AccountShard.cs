using Lab.EventSourcing;
using Lab.SharedKernel;

namespace Lab.Accounts.Domain;

public sealed record AccountShardState(string Id, Guid AccountId, int Shard, string Currency, string TenantId, decimal Credited, string[] Tokens);

/// <summary>
/// One sub-balance of a hot account. It only receives credits and never pays anything out: money leaves it only when the primary account
/// sweeps it, and that sweep is recorded on the primary stream, so a shard's total only grows.
/// </summary>
public sealed class AccountShard : AggregateRoot<string>, ISnapshotable<AccountShardState>
{
    private readonly HashSet<string> _tokens = [];

    private AccountShard()
    {
    }

    public Guid AccountId { get; private set; }
    public int Shard { get; private set; }
    public string Currency { get; private set; } = string.Empty;
    public string TenantId { get; private set; } = "default";

    /// <summary>Everything the shard ever received.</summary>
    public decimal Credited { get; private set; }

    public static string IdOf(Guid accountId, int shard) => $"{accountId}.{shard}";

    public static AccountShard Open(Guid accountId, int shard, string currency, string tenantId, DateTimeOffset now)
    {
        var account = new AccountShard();
        account.Raise(new AccountShardOpened(Guid.CreateVersion7(), now, accountId, shard, currency, tenantId));
        return account;
    }

    public AccountShardState CaptureSnapshot() => new(Id, AccountId, Shard, Currency, TenantId, Credited, [.. _tokens]);

    public void RestoreSnapshot(AccountShardState state)
    {
        Id = state.Id;
        AccountId = state.AccountId;
        Shard = state.Shard;
        Currency = state.Currency;
        TenantId = state.TenantId;
        Credited = state.Credited;
        _tokens.Clear();
        _tokens.UnionWith(state.Tokens);
    }

    public bool HasToken(string token) => _tokens.Contains(token);

    /// <summary>The token is the reference when there is one, otherwise the Idempotency-Key, and it is also what routes the credit here: a retry lands on this shard and is a no-op.</summary>
    public Result Credit(decimal amount, string token, string? reference, Guid? counterpartyAccountId, DateTimeOffset now)
    {
        if (amount <= 0)
        {
            return AccountErrors.InvalidAmount;
        }

        if (_tokens.Contains(token))
        {
            return Result.Success();
        }

        var money = Money.FromMajor(amount, Currency);
        if (money.IsFailure)
        {
            return money.Error;
        }

        var total = Money.FromMajor(Credited, money.Value.Currency);
        if (total.IsFailure)
        {
            return total.Error;
        }

        if (!total.Value.TryAdd(money.Value, out var newTotal))
        {
            return MoneyErrors.OutOfRange;
        }

        Raise(new AccountShardCredited(
            Guid.CreateVersion7(), now, money.Value.Minor, newTotal.Minor, money.Value.Currency.Code, token, reference, counterpartyAccountId));
        return Result.Success();
    }

    protected override void When(IDomainEvent @event)
    {
        switch (@event)
        {
            case AccountShardOpened e:
                Id = IdOf(e.AccountId, e.Shard);
                AccountId = e.AccountId;
                Shard = e.Shard;
                Currency = e.Currency;
                TenantId = e.TenantId;
                break;
            case AccountShardCredited e:
                Credited += e.Amount.ToMajor();
                _tokens.Add(e.Token);
                break;
            default:
                throw new InvalidOperationException($"Unhandled event {@event.GetType().Name}.");
        }
    }
}
