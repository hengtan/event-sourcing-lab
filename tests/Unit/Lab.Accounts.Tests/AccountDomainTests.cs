using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.SharedKernel;

namespace Lab.Accounts.Tests;

public class AccountDomainTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    private static Account Opened()
    {
        var result = Account.Open(Guid.NewGuid(), Guid.NewGuid(), "brl", Now);
        return result.Value;
    }

    [Fact]
    public void Replaying_the_canonical_stream_gives_5650()
    {
        var id = Guid.NewGuid();
        IDomainEvent[] history =
        [
            new AccountOpened(Guid.NewGuid(), Now, id, Guid.NewGuid(), "BRL"),
            new MoneyDeposited(Guid.NewGuid(), Now, 1_000_000, "BRL", null),
            new MoneyWithdrawn(Guid.NewGuid(), Now, 150_000, "BRL", null),
            new MoneyTransferred(Guid.NewGuid(), Now, 200_000, "BRL", Guid.NewGuid(), "pix-1"),
            new CardPurchaseAuthorized(Guid.NewGuid(), Now, 85_000, "BRL", "Mercado Livre", null),
        ];

        var account = (Account)Activator.CreateInstance(typeof(Account), nonPublic: true)!;
        account.LoadFromHistory(history);

        account.Balance.ShouldBe(5_650m);
        account.Version.ShouldBe(4);
        account.Id.ShouldBe(id);
    }

    [Fact]
    public void Opening_normalizes_currency_and_raises_one_event()
    {
        var account = Opened();

        account.Currency.ShouldBe("BRL");
        account.UncommittedEvents.Count.ShouldBe(1);
        account.Balance.ShouldBe(0m);
    }

    [Theory]
    [InlineData("")]
    [InlineData("BR")]
    [InlineData("B1L")]
    public void Opening_rejects_invalid_currency(string currency) =>
        Account.Open(Guid.NewGuid(), Guid.NewGuid(), currency, Now).Error.ShouldBe(AccountErrors.InvalidCurrency);

    [Fact]
    public void Withdraw_beyond_balance_is_a_business_rule_failure_and_raises_nothing()
    {
        var account = Opened();
        account.Deposit(100m, Now);
        var before = account.UncommittedEvents.Count;

        var result = account.Withdraw(100.01m, Now);

        result.Error.ShouldBe(AccountErrors.InsufficientFunds);
        account.UncommittedEvents.Count.ShouldBe(before);
        account.Balance.ShouldBe(100m);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Non_positive_amounts_are_rejected(double amount)
    {
        var account = Opened();
        account.Deposit((decimal)amount, Now).Error.ShouldBe(AccountErrors.InvalidAmount);
        account.Withdraw((decimal)amount, Now).Error.ShouldBe(AccountErrors.InvalidAmount);
    }

    [Fact]
    public void A_repeated_reference_is_a_no_op()
    {
        var account = Opened();

        account.Deposit(50m, Now, "ref-1").IsSuccess.ShouldBeTrue();
        account.Deposit(50m, Now, "ref-1").IsSuccess.ShouldBeTrue();

        account.Balance.ShouldBe(50m);
    }

    [Fact]
    public void Reference_idempotency_survives_a_reload_from_history()
    {
        var account = Opened();
        account.Deposit(50m, Now, "ref-1");

        var reloaded = (Account)Activator.CreateInstance(typeof(Account), nonPublic: true)!;
        reloaded.LoadFromHistory(account.UncommittedEvents);
        reloaded.Deposit(50m, Now, "ref-1");

        reloaded.Balance.ShouldBe(50m);
        reloaded.UncommittedEvents.ShouldBeEmpty();
    }

    [Fact]
    public void Transfer_to_the_same_account_is_rejected()
    {
        var account = Opened();
        account.Deposit(10m, Now);

        account.TransferOut(account.Id, 5m, Now, "t1").Error.ShouldBe(AccountErrors.SameAccount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_card_purchase_without_a_merchant_is_refused_and_raises_nothing(string merchant)
    {
        var account = Opened();
        account.Deposit(100m, Now);
        var before = account.UncommittedEvents.Count;

        var result = account.AuthorizeCardPurchase(10m, merchant, Now);

        result.Error.Code.ShouldBe("card.merchant_required");
        result.Error.Type.ShouldBe(ErrorType.Validation);
        account.UncommittedEvents.Count.ShouldBe(before);
    }
}
