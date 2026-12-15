using System.Text;
using Lab.Accounts.Domain;
using Lab.EventSourcing;

namespace Lab.Accounts.Tests;

public class EventVersioningTests
{
    private static EventSerializer Serializer()
    {
        var registry = new EventTypeRegistry([typeof(Account).Assembly]);
        return new EventSerializer(registry, new UpcasterChain(registry, AccountUpcasters.All));
    }

    private static readonly byte[] BrlStreamHead = Encoding.UTF8.GetBytes(
        """{"eventId":"0198a3b0-0000-7000-8000-0000000000a0","occurredAt":"2024-01-01T00:00:00+00:00","accountId":"0198a3b0-0000-7000-8000-0000000000a1","holderId":"0198a3b0-0000-7000-8000-0000000000a2","currency":"BRL","tenantId":"default"}""");

    [Fact]
    public void A_deposit_stored_before_the_channel_existed_reads_as_a_legacy_deposit()
    {
        var old = Encoding.UTF8.GetBytes("""{"eventId":"0198a3b0-0000-7000-8000-000000000001","occurredAt":"2024-03-01T12:00:00+00:00","amount":250.5,"reference":"pix-1"}""");

        var read = Serializer().Deserialize("account.money-deposited.v1", old, BrlStreamHead);

        var deposit = read.ShouldBeOfType<MoneyDeposited>();
        deposit.AmountMinor.ShouldBe(25_050);
        deposit.Currency.ShouldBe("BRL");
        deposit.Amount.ToMajor().ShouldBe(250.5m);
        deposit.Reference.ShouldBe("pix-1");
        deposit.Channel.ShouldBe(DepositChannels.Legacy);
    }

    [Fact]
    public void A_new_deposit_is_written_with_the_v3_name_the_channel_and_minor_units()
    {
        var registry = new EventTypeRegistry([typeof(Account).Assembly]);
        var @event = new MoneyDeposited(Guid.NewGuid(), DateTimeOffset.UtcNow, 1000, "BRL", null);

        registry.NameOf(typeof(MoneyDeposited)).ShouldBe("account.money-deposited.v3");
        var json = Encoding.UTF8.GetString(EventSerializer.Serialize(@event));
        json.ShouldContain("\"channel\":\"api\"");
        json.ShouldContain("\"amountMinor\":1000,\"currency\":\"BRL\"");
    }

    [Fact]
    public void The_external_kafka_contract_keeps_its_v1_name_while_the_internal_event_moved_to_v3()
    {
        Lab.Accounts.Contracts.AccountEventTypes.MoneyDeposited.ShouldBe("account.money-deposited.v1");
    }
}
