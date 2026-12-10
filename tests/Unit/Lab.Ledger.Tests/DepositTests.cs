using Lab.EventSourcing;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Tests;

public class DepositTests
{
    private static OpenDepositCommand Open(Guid customer, long principal, int days = 90, int bps = 200, string merchant = "acme", string? key = null) =>
        new(Harness.Tenant, customer, Harness.Ccy, principal, days, bps, merchant, key ?? Guid.NewGuid().ToString());

    private static async Task<TermDeposit?> Load(Harness h, Guid id) =>
        await h.Sp.GetRequiredService<IAggregateRepository<TermDeposit, Guid>>().LoadAsync(id, default);

    [Fact]
    public async Task Opening_locks_the_principal_and_pays_the_reward_up_front()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 1_000_00);

        var id = (await h.Send<OpenDepositCommand, Guid>(Open(customer, 1_000_00))).Value;

        (await Load(h, id))!.Status.ShouldBe(TermDepositStatus.Active);
        (await h.Wallet(customer)).ShouldBe(20_00);
        (await h.Journals.BalanceAsync(AccountCode.TermDeposit("uk", customer, "GBP"), default)).ShouldBe(1_000_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task The_merchant_funds_the_reward_not_the_bank()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 1_000_00);
        await h.Send<OpenDepositCommand, Guid>(Open(customer, 1_000_00, bps: 300, merchant: "globex"));

        (await h.Journals.BalanceAsync(AccountCode.RewardFunding("uk", "globex", "GBP"), default)).ShouldBe(-30_00);
    }

    [Fact]
    public async Task Without_enough_money_the_deposit_is_cancelled_and_nothing_moves()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 50_00);

        var result = await h.Send<OpenDepositCommand, Guid>(Open(customer, 1_000_00));

        result.Error.Code.ShouldBe("ledger.insufficient_funds");
        (await h.Wallet(customer)).ShouldBe(50_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task Redeeming_early_takes_the_reward_back()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 1_000_00);
        var id = (await h.Send<OpenDepositCommand, Guid>(Open(customer, 1_000_00))).Value;
        h.Time.Advance(TimeSpan.FromDays(10));

        (await h.Send<RedeemDepositCommand, Unit>(new(id, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        (await h.Wallet(customer)).ShouldBe(1_000_00);
        (await h.Journals.BalanceAsync(AccountCode.RewardFunding("uk", "acme", "GBP"), default)).ShouldBe(0);
        (await Load(h, id))!.Status.ShouldBe(TermDepositStatus.Redeemed);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task Redeeming_at_maturity_keeps_the_reward()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 1_000_00);
        var id = (await h.Send<OpenDepositCommand, Guid>(Open(customer, 1_000_00, days: 30))).Value;
        h.Time.Advance(TimeSpan.FromDays(31));

        (await h.Send<RedeemDepositCommand, Unit>(new(id, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        (await h.Wallet(customer)).ShouldBe(1_020_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_deposit_cannot_be_redeemed_twice()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 1_000_00);
        var id = (await h.Send<OpenDepositCommand, Guid>(Open(customer, 1_000_00))).Value;
        await h.Send<RedeemDepositCommand, Unit>(new(id, Guid.NewGuid().ToString()));

        var again = await h.Send<RedeemDepositCommand, Unit>(new(id, Guid.NewGuid().ToString()));

        again.IsFailure.ShouldBeTrue();
        (await h.Wallet(customer)).ShouldBe(1_000_00);
    }

    [Fact]
    public async Task Opening_twice_with_the_same_key_gives_the_same_deposit_and_moves_money_once()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 2_000_00);
        var command = Open(customer, 1_000_00, key: "same");

        var first = await h.Send<OpenDepositCommand, Guid>(command);
        var second = await h.Send<OpenDepositCommand, Guid>(command);

        second.Value.ShouldBe(first.Value);
        (await h.Journals.BalanceAsync(AccountCode.TermDeposit("uk", customer, "GBP"), default)).ShouldBe(1_000_00);
    }

    [Fact]
    public async Task A_retry_after_the_journal_was_posted_but_before_the_event_converges()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 1_000_00);
        var id = (await h.Send<OpenDepositCommand, Guid>(Open(customer, 1_000_00))).Value;
        var deposit = (await Load(h, id))!;

        var lockIn = Books.LockPrincipal(deposit, h.Time.GetUtcNow());
        (await h.Journals.PostAsync(lockIn.Value, default)).Value.ShouldBe(PostOutcome.Duplicate);
        (await h.Send<AdvanceDepositCommand, Unit>(new(id, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        (await h.Journals.BalanceAsync(AccountCode.TermDeposit("uk", customer, "GBP"), default)).ShouldBe(1_000_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Theory]
    [InlineData(0, 90, 200)]
    [InlineData(100, 0, 200)]
    [InlineData(100, 90, -1)]
    [InlineData(100, 90, 5_001)]
    public async Task Invalid_terms_are_refused(long principal, int days, int bps)
    {
        var h = new Harness();
        var result = await h.Send<OpenDepositCommand, Guid>(Open(Guid.NewGuid(), principal, days, bps));

        result.Error.Code.ShouldBe("deposit.invalid");
    }
}
