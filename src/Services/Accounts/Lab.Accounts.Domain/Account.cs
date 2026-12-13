using Lab.EventSourcing;
using Lab.SharedKernel;

namespace Lab.Accounts.Domain;

public sealed record AccountState(Guid Id, Guid HolderId, string Currency, decimal Balance, string[] References, string TenantId = "default");

public sealed class Account : AggregateRoot<Guid>, ISnapshotable<AccountState>
{
    private readonly HashSet<string> _references = [];

    private Account()
    {
    }

    public Guid HolderId { get; private set; }
    public string TenantId { get; private set; } = "default";
    public string Currency { get; private set; } = string.Empty;
    public decimal Balance { get; private set; }

    public static Account FromHistory(IEnumerable<IDomainEvent> history)
    {
        var account = new Account();
        account.LoadFromHistory(history);
        return account;
    }

    public AccountState CaptureSnapshot() => new(Id, HolderId, Currency, Balance, [.. _references], TenantId);

    public void RestoreSnapshot(AccountState state)
    {
        Id = state.Id;
        HolderId = state.HolderId;
        TenantId = state.TenantId;
        Currency = state.Currency;
        Balance = state.Balance;
        _references.Clear();
        _references.UnionWith(state.References);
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

    /// <summary>A repeated reference is a no-op, which keeps saga steps and retries idempotent inside the aggregate.</summary>
    public Result Deposit(decimal amount, DateTimeOffset now, string? reference = null, Guid? counterpartyAccountId = null)
    {
        if (amount <= 0)
        {
            return AccountErrors.InvalidAmount;
        }

        if (IsDuplicate(reference))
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

        Raise(new MoneyDeposited(Guid.CreateVersion7(), now, amount, reference, DepositChannels.Api, counterpartyAccountId));
        return Result.Success();
    }

    public Result Withdraw(decimal amount, DateTimeOffset now, string? reference = null)
    {
        var check = CheckDebit(amount, reference, out var duplicate);
        if (check.IsFailure || duplicate)
        {
            return check;
        }

        Raise(new MoneyWithdrawn(Guid.CreateVersion7(), now, amount, reference));
        return Result.Success();
    }

    /// <summary>
    /// When the destination's currency is known it must be this account's: the same number of units in another currency is a different amount,
    /// so a transfer between currencies is refused before any money leaves.
    /// </summary>
    public Result TransferOut(Guid destinationAccountId, decimal amount, DateTimeOffset now, string reference, string? destinationCurrency = null)
    {
        if (destinationAccountId == Id)
        {
            return AccountErrors.SameAccount;
        }

        var check = CheckDebit(amount, reference, out var duplicate);
        if (check.IsFailure || duplicate)
        {
            return check;
        }

        if (destinationCurrency is not null && !string.Equals(destinationCurrency, Currency, StringComparison.Ordinal))
        {
            return AccountErrors.CurrencyMismatch;
        }

        Raise(new MoneyTransferred(Guid.CreateVersion7(), now, amount, destinationAccountId, reference));
        return Result.Success();
    }

    public Result AuthorizeCardPurchase(decimal amount, string merchant, DateTimeOffset now, string? reference = null)
    {
        if (string.IsNullOrWhiteSpace(merchant))
        {
            return Error.Validation("card.merchant_required", "A card purchase needs the merchant name.");
        }

        var check = CheckDebit(amount, reference, out var duplicate);
        if (check.IsFailure || duplicate)
        {
            return check;
        }

        Raise(new CardPurchaseAuthorized(Guid.CreateVersion7(), now, amount, merchant, reference));
        return Result.Success();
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
                Balance += e.Amount;
                Track(e.Reference);
                break;
            case MoneyWithdrawn e:
                Balance -= e.Amount;
                Track(e.Reference);
                break;
            case MoneyTransferred e:
                Balance -= e.Amount;
                Track(e.Reference);
                break;
            case CardPurchaseAuthorized e:
                Balance -= e.Amount;
                Track(e.Reference);
                break;
            default:
                throw new InvalidOperationException($"Unhandled event {@event.GetType().Name}.");
        }
    }

    private Result CheckDebit(decimal amount, string? reference, out bool duplicate)
    {
        duplicate = IsDuplicate(reference);
        if (amount <= 0)
        {
            return AccountErrors.InvalidAmount;
        }

        if (duplicate)
        {
            return Result.Success();
        }

        var money = InAccountCurrency(amount);
        if (money.IsFailure)
        {
            return money.Error;
        }

        return Balance < amount ? AccountErrors.InsufficientFunds : Result.Success();
    }

    /// <summary>Events keep the amount in decimal major units, so the stored shape does not change; what changes is that only an exact amount of the account's currency gets in.</summary>
    private Result<Money> InAccountCurrency(decimal amount) => Money.FromMajor(amount, Currency);

    private bool IsDuplicate(string? reference) => reference is not null && _references.Contains(reference);

    private void Track(string? reference)
    {
        if (reference is not null)
        {
            _references.Add(reference);
        }
    }
}
