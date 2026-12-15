using System.Text;
using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.EventSourcing;

namespace Lab.Accounts.Tests;

public sealed class StatementTraceabilityTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static EventSerializer Serializer()
    {
        var registry = new EventTypeRegistry([typeof(Account).Assembly]);
        return new EventSerializer(registry, new UpcasterChain(registry, AccountUpcasters.All));
    }

    private static readonly byte[] BrlStreamHead = Encoding.UTF8.GetBytes("""{"currency":"BRL"}""");

    private static SubscribedEvent Sub(long revision, Guid account, IDomainEvent data, string? correlation = null) =>
        new(revision, StreamId.For("account", account), revision, data, new EventMetadata(correlation));

    [Fact]
    public void A_v2_deposit_written_before_the_counterparty_existed_reads_with_a_null_counterparty()
    {
        var legacy = Encoding.UTF8.GetBytes("""{"eventId":"0198a3b0-0000-7000-8000-000000000001","occurredAt":"2024-03-01T12:00:00+00:00","amount":90,"reference":"k:credit","channel":"api"}""");

        var deposit = Serializer().Deserialize("account.money-deposited.v2", legacy, BrlStreamHead).ShouldBeOfType<MoneyDeposited>();

        deposit.CounterpartyAccountId.ShouldBeNull();
        deposit.Amount.ToMajor().ShouldBe(90m);
    }

    [Fact]
    public void A_v1_deposit_still_upcasts_and_has_no_counterparty()
    {
        var v1 = Encoding.UTF8.GetBytes("""{"eventId":"0198a3b0-0000-7000-8000-000000000001","occurredAt":"2024-03-01T12:00:00+00:00","amount":10,"reference":null}""");

        var deposit = Serializer().Deserialize("account.money-deposited.v1", v1, BrlStreamHead).ShouldBeOfType<MoneyDeposited>();

        deposit.CounterpartyAccountId.ShouldBeNull();
        deposit.Channel.ShouldBe(DepositChannels.Legacy);
    }

    [Fact]
    public void The_counterparty_survives_a_serialize_and_read_round_trip()
    {
        var other = Guid.NewGuid();
        var written = EventSerializer.Serialize(new MoneyDeposited(Guid.NewGuid(), T0, 500, "BRL", "t:credit", DepositChannels.Api, other));

        Serializer().Deserialize("account.money-deposited.v3", written).ShouldBeOfType<MoneyDeposited>().CounterpartyAccountId.ShouldBe(other);
    }

    [Fact]
    public void Replaying_legacy_events_yields_null_counterparties_and_never_crashes()
    {
        var account = Guid.NewGuid();
        var legacy = new MoneyDeposited(Guid.NewGuid(), T0, 10_000, "BRL", "t:credit");
        AccountReadModel? model = null;
        model = AccountProjector.Apply(model, Sub(0, account, new AccountOpened(Guid.NewGuid(), T0, account, Guid.NewGuid(), "BRL")));
        model = AccountProjector.Apply(model, Sub(1, account, legacy));

        model.Statement[1].CounterpartyAccountId.ShouldBeNull();
        model.Statement[1].EventType.ShouldBe("MoneyDeposited");
        JournalProjector.TryEntry(Sub(1, account, legacy), out var entry).ShouldBeTrue();
        entry.CounterpartyAccountId.ShouldBeNull();
    }

    [Fact]
    public void The_statement_and_the_journal_carry_counterparty_event_type_correlation_and_the_same_stable_id()
    {
        var account = Guid.NewGuid();
        var other = Guid.NewGuid();
        var received = new MoneyDeposited(Guid.NewGuid(), T0, 8000, "BRL", "t:credit", DepositChannels.Api, other);
        var sent = new MoneyTransferred(Guid.NewGuid(), T0, 3000, "BRL", other, "t:debit");
        AccountReadModel? model = AccountProjector.Apply(null, Sub(0, account, new AccountOpened(Guid.NewGuid(), T0, account, Guid.NewGuid(), "BRL")));
        model = AccountProjector.Apply(model, Sub(1, account, received, "corr-a"));
        model = AccountProjector.Apply(model, Sub(2, account, sent, "corr-b"));

        model.Statement[1].CounterpartyAccountId.ShouldBe(other);
        model.Statement[1].CorrelationId.ShouldBe("corr-a");
        model.Statement[1].Revision.ShouldBe(1);
        model.Statement[2].CounterpartyAccountId.ShouldBe(other);
        model.Statement[2].EventType.ShouldBe("MoneyTransferred");

        JournalProjector.TryEntry(Sub(2, account, sent, "corr-b"), out var entry).ShouldBeTrue();
        entry.Id.ShouldBe(JournalProjector.IdOf(account, 2));
        entry.CounterpartyAccountId.ShouldBe(other);
        entry.CorrelationId.ShouldBe("corr-b");
        entry.EventType.ShouldBe("MoneyTransferred");
    }

    [Fact]
    public void Card_purchases_and_withdrawals_have_no_invented_counterparty()
    {
        var account = Guid.NewGuid();
        AccountReadModel? model = AccountProjector.Apply(null, Sub(0, account, new AccountOpened(Guid.NewGuid(), T0, account, Guid.NewGuid(), "BRL")));
        model = AccountProjector.Apply(model, Sub(1, account, new CardPurchaseAuthorized(Guid.NewGuid(), T0, 900, "BRL", "Padaria", null)));
        model = AccountProjector.Apply(model, Sub(2, account, new MoneyWithdrawn(Guid.NewGuid(), T0, 100, "BRL", null)));

        model.Statement.Skip(1).ShouldAllBe(l => l.CounterpartyAccountId == null);
        model.Statement[1].Merchant.ShouldBe("Padaria");
    }

    [Fact]
    public void A_deposit_command_records_the_counterparty_on_the_aggregate_event()
    {
        var id = Guid.NewGuid();
        var other = Guid.NewGuid();
        var account = Account.Open(id, Guid.NewGuid(), "BRL", T0).Value;
        account.Deposit(10m, T0, "x:credit", other).IsSuccess.ShouldBeTrue();

        account.UncommittedEvents.OfType<MoneyDeposited>().Single().CounterpartyAccountId.ShouldBe(other);
    }
}
