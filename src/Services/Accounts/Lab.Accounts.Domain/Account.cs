using Lab.EventSourcing;
using Lab.SharedKernel;

namespace Lab.Accounts.Domain;

public sealed record AccountState(
    Guid Id, Guid HolderId, string Currency, decimal Balance, string[] References, string TenantId = "default",
    int HotShards = 0, decimal[]? SweptTotal = null, long[]? SweptUpTo = null, Guid[]? KeyedEvents = null);

/// <summary>What one sweep read from a shard: its last revision and everything it has received up to that revision.</summary>
public sealed record ShardPosition(int Shard, long Revision, decimal Credited);

public sealed class Account : AggregateRoot<Guid>, ISnapshotable<AccountState>
{
    public const int MinHotShards = 2;
    public const int MaxHotShards = 64;

    private readonly HashSet<string> _references = [];
    private readonly HashSet<Guid> _keyedEvents = [];
    private decimal[] _sweptTotal = [];
    private long[] _sweptUpTo = [];

    private Account()
    {
    }

    public Guid HolderId { get; private set; }
    public string TenantId { get; private set; } = "default";
    public string Currency { get; private set; } = string.Empty;
    public decimal Balance { get; private set; }

    /// <summary>Zero for an ordinary account. Once a hot account is split into shards the number never changes, so a credit always lands on the same shard.</summary>
    public int HotShards { get; private set; }

    public bool IsHot => HotShards > 0;

    public IReadOnlyList<decimal> SweptTotal => _sweptTotal;

    public IReadOnlyList<long> SweptUpTo => _sweptUpTo;

    public bool HasReference(string? reference) => IsDuplicate(reference);

    /// <summary>True when a keyed command without a reference already raised this derived event id (<see cref="DerivedId"/>).</summary>
    public bool HasKeyedEvent(Guid? eventId) => eventId is { } id && _keyedEvents.Contains(id);

    public IReadOnlyCollection<Guid> KeyedEvents => _keyedEvents;

    public static Account FromHistory(IEnumerable<IDomainEvent> history)
    {
        var account = new Account();
        account.LoadFromHistory(history);
        return account;
    }

    public AccountState CaptureSnapshot() =>
        new(Id, HolderId, Currency, Balance, [.. _references], TenantId, HotShards, IsHot ? [.. _sweptTotal] : null, IsHot ? [.. _sweptUpTo] : null,
            _keyedEvents.Count > 0 ? [.. _keyedEvents] : null);

    public void RestoreSnapshot(AccountState state)
    {
        Id = state.Id;
        HolderId = state.HolderId;
        TenantId = state.TenantId;
        Currency = state.Currency;
        Balance = state.Balance;
        _references.Clear();
        _references.UnionWith(state.References);
        _keyedEvents.Clear();
        _keyedEvents.UnionWith(state.KeyedEvents ?? []);
        HotShards = state.HotShards;
        _sweptTotal = state.SweptTotal is { } swept ? [.. swept] : new decimal[state.HotShards];
        _sweptUpTo = state.SweptUpTo is { } upTo ? [.. upTo] : [.. Enumerable.Repeat(-1L, state.HotShards)];
    }

    public static Result<Account> Open(Guid id, Guid holderId, string currency, DateTimeOffset now, string tenantId = "default")
    {
        if (id == Guid.Empty || holderId == Guid.Empty)
        {
            return AccountErrors.InvalidId;
        }

        if (currency is not { Length: 3 } || !Lab.SharedKernel.Currency.TryFrom(currency.ToUpperInvariant(), out var iso))
        {
            return AccountErrors.InvalidCurrency;
        }

        var account = new Account();
        account.Raise(new AccountOpened(Guid.CreateVersion7(), now, id, holderId, iso.Code, tenantId));
        return account;
    }

    /// <summary>
    /// A repeated reference is a no-op, which keeps saga steps and retries idempotent inside the aggregate. So is a repeated
    /// <paramref name="eventId"/> derived from the Idempotency-Key, which covers a keyed write that has no reference.
    /// </summary>
    public Result Deposit(decimal amount, DateTimeOffset now, string? reference = null, Guid? counterpartyAccountId = null, Guid? eventId = null)
    {
        if (amount <= 0)
        {
            return AccountErrors.InvalidAmount;
        }

        if (IsDuplicate(reference) || HasKeyedEvent(eventId))
        {
            return Result.Success();
        }

        var money = InAccountCurrency(amount);
        if (money.IsFailure)
        {
            return money.Error;
        }

        var balance = Money.FromMajor(Balance, money.Value.Currency, MidpointRounding.ToZero);
        if (balance.IsFailure || !balance.Value.TryAdd(money.Value, out _))
        {
            return MoneyErrors.OutOfRange;
        }

        Raise(new MoneyDeposited(
            eventId ?? Guid.CreateVersion7(), now, money.Value.Minor, money.Value.Currency.Code, reference, DepositChannels.Api, counterpartyAccountId));
        return Result.Success();
    }

    public Result Withdraw(decimal amount, DateTimeOffset now, string? reference = null, Guid? eventId = null)
    {
        var check = CheckDebit(amount, reference, eventId, out var duplicate);
        if (check.IsFailure || duplicate)
        {
            return check;
        }

        Raise(new MoneyWithdrawn(eventId ?? Guid.CreateVersion7(), now, check.Value!.Minor, check.Value.Currency.Code, reference));
        return Result.Success();
    }

    /// <summary>
    /// When the destination's currency is known it must be this account's: the same number of units in another currency is a different amount,
    /// so a transfer between currencies is refused before any money leaves.
    /// </summary>
    public Result TransferOut(
        Guid destinationAccountId, decimal amount, DateTimeOffset now, string reference, string? destinationCurrency = null, Guid? eventId = null)
    {
        if (destinationAccountId == Id)
        {
            return AccountErrors.SameAccount;
        }

        var check = CheckDebit(amount, reference, eventId, out var duplicate);
        if (check.IsFailure || duplicate)
        {
            return check;
        }

        if (destinationCurrency is not null && !string.Equals(destinationCurrency, Currency, StringComparison.Ordinal))
        {
            return AccountErrors.CurrencyMismatch;
        }

        Raise(new MoneyTransferred(eventId ?? Guid.CreateVersion7(), now, check.Value!.Minor, check.Value.Currency.Code, destinationAccountId, reference));
        return Result.Success();
    }

    public Result AuthorizeCardPurchase(decimal amount, string merchant, DateTimeOffset now, string? reference = null, Guid? eventId = null)
    {
        if (string.IsNullOrWhiteSpace(merchant))
        {
            return Error.Validation("card.merchant_required", "A card purchase needs the merchant name.");
        }

        if (CardData.AnyIn(merchant, reference))
        {
            return CardData.Rejected;
        }

        var check = CheckDebit(amount, reference, eventId, out var duplicate);
        if (check.IsFailure || duplicate)
        {
            return check;
        }

        Raise(new CardPurchaseAuthorized(eventId ?? Guid.CreateVersion7(), now, check.Value!.Minor, check.Value.Currency.Code, merchant, reference));
        return Result.Success();
    }

    /// <summary>Turning an account hot twice is a no-op, even with another shard count: the first count is the one every credit was routed by.</summary>
    public Result EnableHot(int shards, DateTimeOffset now)
    {
        if (IsHot)
        {
            return Result.Success();
        }

        if (shards is < MinHotShards or > MaxHotShards)
        {
            return AccountErrors.InvalidShardCount;
        }

        Raise(new HotAccountEnabled(Guid.CreateVersion7(), now, shards));
        return Result.Success();
    }

    /// <summary>
    /// Moves into the primary balance what each shard received since the last sweep. A shard only grows, so its total at a revision is a fact
    /// that never changes: a position at or behind the watermark was already swept and is skipped, which makes a repeated sweep a no-op.
    /// </summary>
    public Result<decimal> SweepShards(IEnumerable<ShardPosition> positions, DateTimeOffset now)
    {
        if (!IsHot)
        {
            return AccountErrors.NotHot;
        }

        var moved = 0m;
        foreach (var p in positions)
        {
            if (p.Shard < 0 || p.Shard >= HotShards)
            {
                return AccountErrors.InvalidShardCount;
            }

            if (p.Revision <= _sweptUpTo[p.Shard])
            {
                continue;
            }

            if (p.Credited < _sweptTotal[p.Shard])
            {
                return AccountErrors.ShardWentBackwards;
            }

            var amount = p.Credited - _sweptTotal[p.Shard];
            if (amount == 0m)
            {
                continue;
            }

            var credited = InAccountCurrency(p.Credited);
            var swept = InAccountCurrency(amount);
            if (credited.IsFailure || swept.IsFailure)
            {
                return credited.IsFailure ? credited.Error : swept.Error;
            }

            Raise(new ShardSwept(Guid.CreateVersion7(), now, p.Shard, p.Revision, credited.Value.Minor, swept.Value.Minor, Currency));
            moved += amount;
        }

        return moved;
    }

    protected override void When(IDomainEvent @event)
    {
        switch (@event)
        {
            case AccountOpened e:
                Id = e.AccountId;
                HolderId = e.HolderId;
                TenantId = e.TenantId;
                Currency = e.Currency;
                break;
            case MoneyDeposited e:
                Balance += e.Amount.ToMajor();
                Track(e.Reference, e.EventId);
                break;
            case MoneyWithdrawn e:
                Balance -= e.Amount.ToMajor();
                Track(e.Reference, e.EventId);
                break;
            case MoneyTransferred e:
                Balance -= e.Amount.ToMajor();
                Track(e.Reference, e.EventId);
                break;
            case CardPurchaseAuthorized e:
                Balance -= e.Amount.ToMajor();
                Track(e.Reference, e.EventId);
                break;
            case HotAccountEnabled e:
                HotShards = e.Shards;
                _sweptTotal = new decimal[e.Shards];
                _sweptUpTo = [.. Enumerable.Repeat(-1L, e.Shards)];
                break;
            case ShardSwept e:
                Balance += e.Amount.ToMajor();
                _sweptTotal[e.Shard] = e.Credited.ToMajor();
                _sweptUpTo[e.Shard] = e.ShardRevision;
                break;
            default:
                throw new InvalidOperationException($"Unhandled event {@event.GetType().Name}.");
        }
    }

    /// <summary>A repeat succeeds with no amount, so the caller raises nothing; a new debit succeeds with the exact amount in the account's currency.</summary>
    private Result<Money?> CheckDebit(decimal amount, string? reference, Guid? eventId, out bool duplicate)
    {
        duplicate = IsDuplicate(reference) || HasKeyedEvent(eventId);
        if (amount <= 0)
        {
            return AccountErrors.InvalidAmount;
        }

        if (duplicate)
        {
            return Result.Success<Money?>(null);
        }

        var money = InAccountCurrency(amount);
        if (money.IsFailure)
        {
            return money.Error;
        }

        return Balance < amount ? AccountErrors.InsufficientFunds : money.Value;
    }

    /// <summary>The command still takes decimal major units at the edge; only an exact amount of the account's currency gets in, and the event stores it in minor units.</summary>
    private Result<Money> InAccountCurrency(decimal amount) => Money.FromMajor(amount, Currency);

    private bool IsDuplicate(string? reference) => reference is not null && _references.Contains(reference);

    /// <summary>A reference already makes a repeat a no-op, so only a derived id of an event without one is kept, which keeps the snapshot small.</summary>
    private void Track(string? reference, Guid eventId)
    {
        if (reference is not null)
        {
            _references.Add(reference);
        }
        else if (DerivedId.IsDerived(eventId))
        {
            _keyedEvents.Add(eventId);
        }
    }
}
