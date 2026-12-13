using System.Text;
using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.Application;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Accounts.Tests;

public class AccountMoneyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private static Account Opened(string currency) => Account.Open(Guid.NewGuid(), Guid.NewGuid(), currency, Now).Value;

    [Theory]
    [InlineData("XYZ")]
    [InlineData("ABC")]
    public void Opening_refuses_a_code_that_is_not_a_supported_iso_currency(string currency) =>
        Account.Open(Guid.NewGuid(), Guid.NewGuid(), currency, Now).Error.ShouldBe(AccountErrors.InvalidCurrency);

    [Theory]
    [InlineData("jpy", "JPY")]
    [InlineData("Kwd", "KWD")]
    public void Opening_stores_the_iso_code_in_upper_case(string given, string stored) =>
        Opened(given).Currency.ShouldBe(stored);

    [Theory]
    [InlineData("BRL", "0.001")]
    [InlineData("BRL", "10.005")]
    [InlineData("JPY", "1.5")]
    [InlineData("KWD", "0.0001")]
    public void An_amount_finer_than_the_currency_minor_unit_is_refused_and_raises_nothing(string currency, string amount)
    {
        var account = Opened(currency);
        account.Deposit(1_000m, Now);
        var before = account.UncommittedEvents.Count;
        var value = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);

        account.Deposit(value, Now).Error.ShouldBe(MoneyErrors.TooManyDecimals);
        account.Withdraw(value, Now).Error.ShouldBe(MoneyErrors.TooManyDecimals);
        account.AuthorizeCardPurchase(value, "Shop", Now).Error.ShouldBe(MoneyErrors.TooManyDecimals);
        account.TransferOut(Guid.NewGuid(), value, Now, "t-1").Error.ShouldBe(MoneyErrors.TooManyDecimals);
        account.UncommittedEvents.Count.ShouldBe(before);
        account.Balance.ShouldBe(1_000m);
    }

    [Theory]
    [InlineData("BRL", "10.50")]
    [InlineData("JPY", "1500")]
    [InlineData("KWD", "0.125")]
    public void An_exact_amount_of_the_currency_is_accepted_and_stored_as_given(string currency, string amount)
    {
        var account = Opened(currency);
        var value = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);

        account.Deposit(value, Now).IsSuccess.ShouldBeTrue();

        account.UncommittedEvents.OfType<MoneyDeposited>().Single().Amount.ShouldBe(value);
        account.Balance.ShouldBe(value);
    }

    [Fact]
    public void A_deposit_that_would_take_the_balance_past_the_minor_unit_range_is_refused()
    {
        var account = Opened("BRL");
        account.Deposit(90_000_000_000_000_000m, Now).IsSuccess.ShouldBeTrue();

        account.Deposit(3_000_000_000_000_000m, Now).Error.ShouldBe(MoneyErrors.OutOfRange);
        account.Deposit(100_000_000_000_000_000m, Now).Error.ShouldBe(MoneyErrors.OutOfRange);
        account.Balance.ShouldBe(90_000_000_000_000_000m);
    }

    [Fact]
    public void A_transfer_to_an_account_in_another_currency_is_refused_before_money_leaves()
    {
        var account = Opened("BRL");
        account.Deposit(100m, Now);
        var before = account.UncommittedEvents.Count;

        account.TransferOut(Guid.NewGuid(), 10m, Now, "t-1", destinationCurrency: "JPY").Error.ShouldBe(AccountErrors.CurrencyMismatch);

        account.UncommittedEvents.Count.ShouldBe(before);
        account.TransferOut(Guid.NewGuid(), 10m, Now, "t-2", destinationCurrency: "BRL").IsSuccess.ShouldBeTrue();
        account.TransferOut(Guid.NewGuid(), 10m, Now, "t-3").IsSuccess.ShouldBeTrue();
        account.Balance.ShouldBe(80m);
    }

    [Fact]
    public async Task The_transfer_handler_reads_the_destination_currency_and_refuses_a_mix()
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddInMemoryEventStore().AddInMemoryIdempotency().AddAccountsApplication();
        await using var sp = services.BuildServiceProvider();
        var open = sp.GetRequiredService<ICommandHandler<OpenAccountCommand, Guid>>();
        var brl = (await open.HandleAsync(new OpenAccountCommand(Guid.NewGuid(), "BRL", Guid.NewGuid().ToString()), default)).Value;
        var otherBrl = (await open.HandleAsync(new OpenAccountCommand(Guid.NewGuid(), "BRL", Guid.NewGuid().ToString()), default)).Value;
        var jpy = (await open.HandleAsync(new OpenAccountCommand(Guid.NewGuid(), "JPY", Guid.NewGuid().ToString()), default)).Value;
        await sp.GetRequiredService<ICommandHandler<DepositCommand, Unit>>().HandleAsync(new DepositCommand(brl, 100m, Guid.NewGuid().ToString()), default);
        var transfer = sp.GetRequiredService<ICommandHandler<TransferOutCommand, Unit>>();

        (await transfer.HandleAsync(new TransferOutCommand(brl, jpy, 10m, "mix-1"), default)).Error.ShouldBe(AccountErrors.CurrencyMismatch);
        (await transfer.HandleAsync(new TransferOutCommand(brl, otherBrl, 10m, "same-1"), default)).IsSuccess.ShouldBeTrue();
        (await transfer.HandleAsync(new TransferOutCommand(brl, Guid.NewGuid(), 10m, "missing-1"), default)).IsSuccess.ShouldBeTrue();

        (await sp.GetRequiredService<IAggregateRepository<Account, Guid>>().LoadAsync(brl, default))!.Balance.ShouldBe(80m);
    }

    [Fact]
    public void A_stream_recorded_in_the_current_format_replays_unchanged_including_an_amount_finer_than_a_cent()
    {
        var registry = new EventTypeRegistry([typeof(Account).Assembly]);
        var serializer = new EventSerializer(registry, new UpcasterChain(registry, AccountUpcasters.All));
        var id = Guid.Parse("0198a3b0-0000-7000-8000-0000000000aa");
        (string Type, string Json)[] stored =
        [
            ("account.opened.v1", $$"""{"eventId":"0198a3b0-0000-7000-8000-000000000001","occurredAt":"2025-01-01T09:00:00+00:00","accountId":"{{id}}","holderId":"0198a3b0-0000-7000-8000-0000000000bb","currency":"BRL","tenantId":"default"}"""),
            ("account.money-deposited.v1", """{"eventId":"0198a3b0-0000-7000-8000-000000000002","occurredAt":"2025-01-02T09:00:00+00:00","amount":250.5,"reference":"pix-1"}"""),
            ("account.money-deposited.v2", """{"eventId":"0198a3b0-0000-7000-8000-000000000003","occurredAt":"2025-01-03T09:00:00+00:00","amount":0.005,"reference":"legacy-fraction","channel":"api","counterpartyAccountId":null}"""),
            ("account.money-withdrawn.v1", """{"eventId":"0198a3b0-0000-7000-8000-000000000004","occurredAt":"2025-01-04T09:00:00+00:00","amount":50.25,"reference":null}"""),
            ("account.money-transferred.v1", """{"eventId":"0198a3b0-0000-7000-8000-000000000005","occurredAt":"2025-01-05T09:00:00+00:00","amount":100,"destinationAccountId":"0198a3b0-0000-7000-8000-0000000000cc","reference":"t-1"}"""),
            ("account.card-purchase-authorized.v1", """{"eventId":"0198a3b0-0000-7000-8000-000000000006","occurredAt":"2025-01-06T09:00:00+00:00","amount":0.25,"merchant":"Bakery","reference":null}"""),
        ];

        var account = Account.FromHistory(stored.Select(e => serializer.Deserialize(e.Type, Encoding.UTF8.GetBytes(e.Json))));

        account.Id.ShouldBe(id);
        account.Version.ShouldBe(5);
        account.Balance.ShouldBe(100.005m);
        account.Deposit(0.005m, Now, "legacy-fraction").IsSuccess.ShouldBeTrue();
        account.Deposit(1m, Now).IsSuccess.ShouldBeTrue();
        account.Withdraw(101m, Now).IsSuccess.ShouldBeTrue();
        account.UncommittedEvents.Count.ShouldBe(2);
        account.Balance.ShouldBe(0.005m);
        account.Withdraw(0.01m, Now).Error.ShouldBe(AccountErrors.InsufficientFunds);
    }

    [Fact]
    public void New_events_keep_the_stored_shape_with_the_amount_in_major_units()
    {
        var account = Opened("BRL");
        account.Deposit(12.34m, Now, "pix-9");

        var json = Encoding.UTF8.GetString(EventSerializer.Serialize(account.UncommittedEvents.OfType<MoneyDeposited>().Single()));

        json.ShouldContain("\"amount\":12.34");
        json.ShouldNotContain("minor", Case.Insensitive);
    }
}
