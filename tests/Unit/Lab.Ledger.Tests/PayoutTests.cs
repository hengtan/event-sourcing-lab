using Lab.Banking;
using Lab.EventSourcing;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Tests;

public class PayoutTests
{
    private static RequestPayoutCommand Request(Guid customer, long amount, string destination = "GB29NWBK60161331926819", string? key = null) =>
        new(Harness.Tenant, customer, Harness.Ccy, amount, destination, key ?? Guid.NewGuid().ToString());

    private static async Task<Payout> Load(Harness h, Guid id) =>
        (await h.Sp.GetRequiredService<IAggregateRepository<Payout, Guid>>().LoadAsync(id, default))!;

    private static Task<Result<Unit>> Event(Harness h, Guid id, string type, long amount, string? eventId = null, string transfer = "tr_1") =>
        h.Send<ApplyBankEventCommand, Unit>(new(type, id.ToString("N"), transfer, amount, Harness.Ccy, eventId ?? Guid.NewGuid().ToString()));

    private static Task<long> Hold(Harness h, Guid customer) => h.Journals.BalanceAsync(AccountCode.Hold(Harness.Tenant, customer, Harness.Ccy), default);

    private static Task<long> Clearing(Harness h) => h.Journals.BalanceAsync(AccountCode.Clearing(Harness.Tenant, Harness.Ccy), default);

    [Fact]
    public async Task Requesting_holds_the_money_and_sends_it_to_the_bank()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);

        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;

        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Submitted);
        (await h.Wallet(customer)).ShouldBe(300_00);
        (await Hold(h, customer)).ShouldBe(200_00);
        h.Bank.Transfers.Count.ShouldBe(1);
    }

    [Fact]
    public async Task The_bank_settling_moves_the_held_money_out()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;

        (await Event(h, id, BankEventTypes.Settled, 200_00)).IsSuccess.ShouldBeTrue();

        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Settled);
        (await Hold(h, customer)).ShouldBe(0);
        (await h.Wallet(customer)).ShouldBe(300_00);
        (await Clearing(h)).ShouldBe(-300_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task The_bank_refusing_later_returns_the_money()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;

        await Event(h, id, BankEventTypes.Failed, 200_00);

        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Failed);
        (await h.Wallet(customer)).ShouldBe(500_00);
        (await Hold(h, customer)).ShouldBe(0);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_bank_that_is_down_leaves_the_money_held_and_the_payout_requested()
    {
        var h = new Harness();
        h.Bank.Mode = BankMode.Unavailable;
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);

        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;

        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Requested);
        (await Hold(h, customer)).ShouldBe(200_00);
    }

    [Fact]
    public async Task Advancing_after_the_bank_recovers_sends_it_once()
    {
        var h = new Harness();
        h.Bank.Mode = BankMode.Unavailable;
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;
        h.Bank.Mode = BankMode.Pending;

        (await h.Send<AdvancePayoutCommand, Unit>(new(id, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();
        (await h.Send<AdvancePayoutCommand, Unit>(new(id, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Submitted);
        h.Bank.Transfers.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Advancing_while_the_bank_is_still_down_reports_it_and_keeps_the_money_held()
    {
        var h = new Harness();
        h.Bank.Mode = BankMode.Unavailable;
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;

        var again = await h.Send<AdvancePayoutCommand, Unit>(new(id, Guid.NewGuid().ToString()));

        again.Error.Code.ShouldBe("payout.bank_unavailable");
        (await Hold(h, customer)).ShouldBe(200_00);
    }

    [Fact]
    public async Task A_bank_that_refuses_for_good_fails_the_payout_and_returns_the_money()
    {
        var h = new Harness();
        h.Bank.Mode = BankMode.Reject;
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);

        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00, "closed-account"))).Value;

        var payout = await Load(h, id);
        payout.Status.ShouldBe(PayoutStatus.Failed);
        payout.FailureReason.ShouldBe("bank.destination_closed");
        (await h.Wallet(customer)).ShouldBe(500_00);
    }

    [Fact]
    public async Task A_bank_that_settles_in_its_first_answer_is_settled_at_once()
    {
        var h = new Harness();
        h.Bank.Mode = BankMode.SettleNow;
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);

        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;

        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Settled);
        (await Hold(h, customer)).ShouldBe(0);
    }

    [Fact]
    public async Task The_same_webhook_twice_moves_money_once()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;

        await Event(h, id, BankEventTypes.Settled, 200_00, "evt_1");
        var again = await Event(h, id, BankEventTypes.Settled, 200_00, "evt_1");

        again.IsSuccess.ShouldBeTrue();
        (await Clearing(h)).ShouldBe(-300_00);
    }

    [Fact]
    public async Task A_second_webhook_for_the_same_outcome_under_another_id_is_still_harmless()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;

        await Event(h, id, BankEventTypes.Settled, 200_00, "evt_1");
        await Event(h, id, BankEventTypes.Settled, 200_00, "evt_2");

        (await Clearing(h)).ShouldBe(-300_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_webhook_that_arrives_before_the_submit_was_recorded_still_settles()
    {
        var h = new Harness();
        h.Bank.Mode = BankMode.Unavailable;
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;

        await Event(h, id, BankEventTypes.Settled, 200_00);
        await Event(h, id, BankEventTypes.Created, 200_00);

        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Settled);
        (await Hold(h, customer)).ShouldBe(0);
    }

    [Fact]
    public async Task A_created_webhook_after_the_final_one_changes_nothing()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;
        await Event(h, id, BankEventTypes.Failed, 200_00);

        await Event(h, id, BankEventTypes.Created, 200_00);

        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Failed);
        (await h.Wallet(customer)).ShouldBe(500_00);
    }

    [Fact]
    public async Task A_contradicting_report_moves_no_money_and_is_refused()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;
        await Event(h, id, BankEventTypes.Settled, 200_00);

        var contradiction = await Event(h, id, BankEventTypes.Failed, 200_00);

        contradiction.Error.Code.ShouldBe("payout.conflicting_outcome");
        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Settled);
        (await h.Wallet(customer)).ShouldBe(300_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_webhook_with_another_amount_is_refused()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;

        var wrong = await Event(h, id, BankEventTypes.Settled, 999_00);

        wrong.Error.Code.ShouldBe("payout.amount_mismatch");
        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Submitted);
    }

    [Fact]
    public async Task A_webhook_for_an_unknown_reference_is_reported_and_changes_nothing()
    {
        var h = new Harness();

        var result = await Event(h, Guid.NewGuid(), BankEventTypes.Settled, 10_00);

        result.Error.Code.ShouldBe("payout.unknown_reference");
    }

    [Fact]
    public async Task Without_enough_money_nothing_is_held_and_nothing_is_sent()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 50_00);

        var result = await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00));

        result.Error.Code.ShouldBe("ledger.insufficient_funds");
        (await h.Wallet(customer)).ShouldBe(50_00);
        h.Bank.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task Requesting_twice_with_the_same_key_holds_the_money_once()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        var command = Request(customer, 200_00, key: "k");

        var first = await h.Send<RequestPayoutCommand, Guid>(command);
        var second = await h.Send<RequestPayoutCommand, Guid>(command);

        second.Value.ShouldBe(first.Value);
        (await Hold(h, customer)).ShouldBe(200_00);
    }

    [Theory]
    [InlineData(0, "dest")]
    [InlineData(-5, "dest")]
    [InlineData(100, " ")]
    public async Task An_invalid_payout_is_refused(long amount, string destination)
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);

        (await h.Send<RequestPayoutCommand, Guid>(Request(customer, amount, destination))).Error.Code.ShouldBe("payout.invalid");
    }
}
