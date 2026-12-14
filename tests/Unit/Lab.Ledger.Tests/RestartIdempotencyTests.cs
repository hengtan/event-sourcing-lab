using Lab.EventSourcing;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Tests;

/// <summary>
/// The Ledger keeps its Idempotency-Key cache in memory, so a restart forgets every key. A retry that reaches the new process must land on
/// the payment, payout or deposit the first process created, not open a second one that sets the same money aside again.
/// </summary>
public class RestartIdempotencyTests
{
    private static async Task<(Harness Before, Guid Customer)> FundedAsync(long amount)
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, amount);
        return (h, customer);
    }

    [Fact]
    public async Task A_card_authorization_retried_after_a_restart_holds_the_money_once()
    {
        var (before, customer) = await FundedAsync(100_00);
        var auth = new AuthorizeCardCommand(Harness.Tenant, customer, Harness.Ccy, 40_00, "coffee", "auth-key");
        var first = (await before.Send<AuthorizeCardCommand, Guid>(auth)).Value;

        var after = before.Restart();
        var retried = await after.Send<AuthorizeCardCommand, Guid>(auth);

        retried.Value.ShouldBe(first);
        (await after.Wallet(customer)).ShouldBe(60_00);
        (await after.Journals.BalanceAsync(AccountCode.Hold(Harness.Tenant, customer, Harness.Ccy), default)).ShouldBe(40_00);
        (await after.Send<AuthorizeCardCommand, Guid>(auth with { AmountMinor = 41_00 })).Error.Code.ShouldBe("idempotency.key_reuse");
    }

    [Fact]
    public async Task A_payout_retried_after_a_restart_holds_and_sends_the_money_once()
    {
        var (before, customer) = await FundedAsync(500_00);
        var request = new RequestPayoutCommand(Harness.Tenant, customer, Harness.Ccy, 200_00, "GB29NWBK60161331926819", "payout-key");
        var first = (await before.Send<RequestPayoutCommand, Guid>(request)).Value;

        var after = before.Restart();
        var retried = await after.Send<RequestPayoutCommand, Guid>(request);

        retried.Value.ShouldBe(first);
        (await after.Wallet(customer)).ShouldBe(300_00);
        after.Bank.Transfers.Count.ShouldBe(1);
        (await after.Send<RequestPayoutCommand, Guid>(request with { Destination = "GB00OTHER" })).Error.Code.ShouldBe("idempotency.key_reuse");
    }

    [Fact]
    public async Task A_payout_the_first_process_could_not_send_is_sent_by_the_retry_after_a_restart_with_the_same_reference()
    {
        var (before, customer) = await FundedAsync(500_00);
        before.Bank.Mode = BankMode.Unavailable;
        var request = new RequestPayoutCommand(Harness.Tenant, customer, Harness.Ccy, 200_00, "GB29NWBK60161331926819", "unsent-key");
        var first = (await before.Send<RequestPayoutCommand, Guid>(request)).Value;

        var after = before.Restart();
        after.Bank.Mode = BankMode.Pending;
        (await after.Send<RequestPayoutCommand, Guid>(request)).Value.ShouldBe(first);

        var payout = await after.Sp.GetRequiredService<IAggregateRepository<Payout, Guid>>().LoadAsync(first, default);
        payout!.Status.ShouldBe(PayoutStatus.Submitted);
        after.Bank.Transfers.Single().Reference.ShouldBe(first.ToString("N"));
        (await after.Wallet(customer)).ShouldBe(300_00);
    }

    [Fact]
    public async Task A_term_deposit_retried_after_a_restart_locks_the_principal_once()
    {
        var (before, customer) = await FundedAsync(2_000_00);
        var open = new OpenDepositCommand(Harness.Tenant, customer, Harness.Ccy, 1_000_00, 90, 200, "acme", "deposit-key");
        var first = (await before.Send<OpenDepositCommand, Guid>(open)).Value;

        var after = before.Restart();
        var retried = await after.Send<OpenDepositCommand, Guid>(open);

        retried.Value.ShouldBe(first);
        (await after.Journals.BalanceAsync(AccountCode.TermDeposit(Harness.Tenant, customer, Harness.Ccy), default)).ShouldBe(1_000_00);
        (await after.Wallet(customer)).ShouldBe(1_020_00);
        (await after.Balanced()).ShouldBeTrue();
    }
}
