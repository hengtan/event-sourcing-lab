using System.Text;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.SharedKernel;

namespace Lab.Accounts.Tests;

public class MinorUnitsUpcasterTests
{
    private static readonly EventTypeRegistry Registry = new([typeof(Account).Assembly]);

    private static readonly EventSerializer Serializer = new(Registry, new UpcasterChain(Registry, AccountUpcasters.All));

    private const string Id = "\"eventId\":\"0198a3b0-0000-7000-8000-000000000001\",\"occurredAt\":\"2025-01-01T09:00:00+00:00\"";

    private static byte[] Head(string currency) => Encoding.UTF8.GetBytes($$"""{"currency":"{{currency}}"}""");

    private static IDomainEvent Read(string type, string body, string currency) =>
        Serializer.Deserialize(type, Encoding.UTF8.GetBytes("{" + Id + "," + body + "}"), Head(currency));

    [Theory]
    [InlineData("BRL", "10.5", 1050)]
    [InlineData("BRL", "0.01", 1)]
    [InlineData("JPY", "1500", 1500)]
    [InlineData("KWD", "0.125", 125)]
    [InlineData("CLF", "1.2345", 12345)]
    public void A_decimal_amount_becomes_minor_units_by_the_exponent_of_the_stream_currency(string currency, string amount, long minor)
    {
        var withdrawn = Read("account.money-withdrawn.v1", "\"amount\":" + amount + ",\"reference\":null", currency).ShouldBeOfType<MoneyWithdrawn>();

        withdrawn.AmountMinor.ShouldBe(minor);
        withdrawn.Currency.ShouldBe(currency);
    }

    [Fact]
    public void Every_old_money_event_reads_as_its_minor_unit_version()
    {
        Read("account.money-deposited.v1", "\"amount\":2,\"reference\":\"r\"", "BRL").ShouldBeOfType<MoneyDeposited>()
            .ShouldSatisfyAllConditions(d => d.AmountMinor.ShouldBe(200), d => d.Channel.ShouldBe(DepositChannels.Legacy));
        Read("account.money-deposited.v2", "\"amount\":2.30,\"reference\":null,\"channel\":\"api\"", "BRL").ShouldBeOfType<MoneyDeposited>()
            .AmountMinor.ShouldBe(230);
        Read("account.money-transferred.v1", "\"amount\":3,\"destinationAccountId\":\"0198a3b0-0000-7000-8000-0000000000cc\",\"reference\":\"t\"", "GBP")
            .ShouldBeOfType<MoneyTransferred>().AmountMinor.ShouldBe(300);
        Read("account.card-purchase-authorized.v1", "\"amount\":4.99,\"merchant\":\"Shop\",\"reference\":null", "USD")
            .ShouldBeOfType<CardPurchaseAuthorized>().AmountMinor.ShouldBe(499);
        Read("account.shard-swept.v1", "\"shard\":1,\"shardRevision\":7,\"credited\":12.50,\"amount\":2.50", "EUR").ShouldBeOfType<ShardSwept>()
            .ShouldSatisfyAllConditions(s => s.CreditedMinor.ShouldBe(1250), s => s.AmountMinor.ShouldBe(250), s => s.Currency.ShouldBe("EUR"));
        Read("account-shard.credited.v1", "\"amount\":1,\"total\":11,\"token\":\"k\",\"reference\":null", "JPY").ShouldBeOfType<AccountShardCredited>()
            .ShouldSatisfyAllConditions(c => c.AmountMinor.ShouldBe(1), c => c.TotalMinor.ShouldBe(11));
    }

    [Theory]
    [InlineData("BRL", "\"amount\":0.001", "money.too_many_decimals")]
    [InlineData("JPY", "\"amount\":1.5", "money.too_many_decimals")]
    [InlineData("BRL", "\"amount\":100000000000000000", "money.out_of_range")]
    [InlineData("BRL", "\"amount\":\"10\"", "not a number")]
    [InlineData("BRL", "\"value\":10", "missing")]
    [InlineData("XYZ", "\"amount\":10", "no supported currency")]
    public void An_amount_that_has_no_exact_minor_unit_value_fails_closed(string currency, string amount, string reason) =>
        Should.Throw<EventUpcastException>(() => Read("account.money-withdrawn.v1", amount + ",\"reference\":null", currency))
            .Reason.ShouldContain(reason);

    [Fact]
    public void A_shard_sweep_fails_closed_when_only_its_running_total_is_inexact() =>
        Should.Throw<EventUpcastException>(() => Read("account.shard-swept.v1", "\"shard\":0,\"shardRevision\":1,\"credited\":1.005,\"amount\":1", "BRL"))
            .Reason.ShouldContain("'credited'");

    [Fact]
    public void Reading_an_old_amount_without_the_stream_head_fails_closed() =>
        Should.Throw<EventUpcastException>(() =>
            Serializer.Deserialize("account.money-withdrawn.v1", Encoding.UTF8.GetBytes("{" + Id + ",\"amount\":1,\"reference\":null}")));

    [Fact]
    public void A_current_event_is_read_without_asking_for_the_stream_head()
    {
        Serializer.NeedsStreamHead("account.money-withdrawn.v2").ShouldBeFalse();
        Serializer.NeedsStreamHead("account.money-withdrawn.v1").ShouldBeTrue();
        Serializer.NeedsStreamHead("account.money-deposited.v1").ShouldBeTrue();
        Serializer.NeedsStreamHead("account.opened.v1").ShouldBeFalse();
        var json = EventSerializer.Serialize(new MoneyWithdrawn(Guid.NewGuid(), DateTimeOffset.UnixEpoch, 700, "BRL", null));

        Serializer.Deserialize("account.money-withdrawn.v2", json).ShouldBeOfType<MoneyWithdrawn>().Amount.ShouldBe(Money.Of(700, Currency.BRL));
    }
}
