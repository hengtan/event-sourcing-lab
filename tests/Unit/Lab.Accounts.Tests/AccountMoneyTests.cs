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

        account.UncommittedEvents.OfType<MoneyDeposited>().Single().Amount.ToMajor().ShouldBe(value);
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

    private static EventSerializer Serializer()
    {
        var registry = new EventTypeRegistry([typeof(Account).Assembly]);
        return new EventSerializer(registry, new UpcasterChain(registry, AccountUpcasters.All));
    }

    private static readonly Guid LegacyId = Guid.Parse("0198a3b0-0000-7000-8000-0000000000aa");

    private static (string Type, string Json)[] DecimalStream(string secondDepositAmount) =>
    [
        ("account.opened.v1", $$"""{"eventId":"0198a3b0-0000-7000-8000-000000000001","occurredAt":"2025-01-01T09:00:00+00:00","accountId":"{{LegacyId}}","holderId":"0198a3b0-0000-7000-8000-0000000000bb","currency":"BRL","tenantId":"default"}"""),
        ("account.money-deposited.v1", """{"eventId":"0198a3b0-0000-7000-8000-000000000002","occurredAt":"2025-01-02T09:00:00+00:00","amount":250.5,"reference":"pix-1"}"""),
        ("account.money-deposited.v2", $$"""{"eventId":"0198a3b0-0000-7000-8000-000000000003","occurredAt":"2025-01-03T09:00:00+00:00","amount":{{secondDepositAmount}},"reference":"legacy-fraction","channel":"api","counterpartyAccountId":null}"""),
        ("account.money-withdrawn.v1", """{"eventId":"0198a3b0-0000-7000-8000-000000000004","occurredAt":"2025-01-04T09:00:00+00:00","amount":50.25,"reference":null}"""),
        ("account.money-transferred.v1", """{"eventId":"0198a3b0-0000-7000-8000-000000000005","occurredAt":"2025-01-05T09:00:00+00:00","amount":100,"destinationAccountId":"0198a3b0-0000-7000-8000-0000000000cc","reference":"t-1"}"""),
        ("account.card-purchase-authorized.v1", """{"eventId":"0198a3b0-0000-7000-8000-000000000006","occurredAt":"2025-01-06T09:00:00+00:00","amount":0.25,"merchant":"Bakery","reference":null}"""),
    ];

    private static IEnumerable<IDomainEvent> Read((string Type, string Json)[] stored)
    {
        var serializer = Serializer();
        var head = Encoding.UTF8.GetBytes(stored[0].Json);
        return stored.Select(e => serializer.Deserialize(e.Type, Encoding.UTF8.GetBytes(e.Json), head));
    }

    [Fact]
    public void A_stream_recorded_with_decimal_amounts_replays_through_the_upcasters_to_the_same_balance()
    {
        var events = Read(DecimalStream("0.05")).ToList();
        var account = Account.FromHistory(events);

        account.Id.ShouldBe(LegacyId);
        account.Version.ShouldBe(5);
        account.Balance.ShouldBe(100.05m);
        events.OfType<MoneyDeposited>().Select(e => (e.AmountMinor, e.Currency)).ShouldBe([(25_050L, "BRL"), (5L, "BRL")]);
        events.OfType<MoneyWithdrawn>().Single().AmountMinor.ShouldBe(5_025);
        events.OfType<MoneyTransferred>().Single().AmountMinor.ShouldBe(10_000);
        events.OfType<CardPurchaseAuthorized>().Single().AmountMinor.ShouldBe(25);
        account.Deposit(0.005m, Now, "legacy-fraction").IsSuccess.ShouldBeTrue();
        account.Deposit(1m, Now).IsSuccess.ShouldBeTrue();
        account.Withdraw(101.05m, Now).IsSuccess.ShouldBeTrue();
        account.UncommittedEvents.Count.ShouldBe(2);
        account.Balance.ShouldBe(0m);
        account.Withdraw(0.01m, Now).Error.ShouldBe(AccountErrors.InsufficientFunds);
    }

    [Theory]
    [InlineData("0.005")]
    [InlineData("1.001")]
    public void A_stored_amount_finer_than_a_cent_fails_closed_on_read_instead_of_being_rounded(string amount)
    {
        var failure = Should.Throw<EventUpcastException>(() => Account.FromHistory(Read(DecimalStream(amount))));

        failure.EventType.ShouldBe("account.money-deposited.v2");
        failure.Reason.ShouldContain(MoneyErrors.TooManyDecimals.Code);
    }

    [Fact]
    public void New_events_are_stored_in_minor_units_with_the_currency_and_no_decimal_amount()
    {
        var account = Opened("BRL");
        account.Deposit(12.34m, Now, "pix-9");

        var json = Encoding.UTF8.GetString(EventSerializer.Serialize(account.UncommittedEvents.OfType<MoneyDeposited>().Single()));

        json.ShouldContain("\"amountMinor\":1234");
        json.ShouldContain("\"currency\":\"BRL\"");
        json.ShouldNotContain("\"amount\":");
    }
}
