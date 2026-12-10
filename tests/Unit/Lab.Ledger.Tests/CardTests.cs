using Lab.EventSourcing;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Tests;

public class CardTests
{
    private static AuthorizeCardCommand Auth(Guid customer, long amount, string merchant = "coffee", string? key = null) =>
        new(Harness.Tenant, customer, Harness.Ccy, amount, merchant, key ?? Guid.NewGuid().ToString());

    private static async Task<CardPayment?> Load(Harness h, Guid id) =>
        await h.Sp.GetRequiredService<IAggregateRepository<CardPayment, Guid>>().LoadAsync(id, default);

    [Fact]
    public async Task Authorizing_holds_the_money_without_spending_it()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);

        await h.Send<AuthorizeCardCommand, Guid>(Auth(customer, 40_00));

        (await h.Wallet(customer)).ShouldBe(60_00);
        (await h.Journals.BalanceAsync(AccountCode.Hold("uk", customer, "GBP"), default)).ShouldBe(40_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task Authorizing_more_than_the_balance_is_declined()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 10_00);

        var result = await h.Send<AuthorizeCardCommand, Guid>(Auth(customer, 40_00));

        result.Error.Code.ShouldBe("ledger.insufficient_funds");
        (await h.Wallet(customer)).ShouldBe(10_00);
    }

    [Fact]
    public async Task A_partial_capture_returns_the_rest_to_the_wallet()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = (await h.Send<AuthorizeCardCommand, Guid>(Auth(customer, 40_00))).Value;

        (await h.Send<CaptureCardCommand, Unit>(new(id, 25_00, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        (await h.Wallet(customer)).ShouldBe(75_00);
        (await h.Journals.BalanceAsync(AccountCode.Hold("uk", customer, "GBP"), default)).ShouldBe(0);
        (await h.Journals.BalanceAsync(AccountCode.Merchant("uk", "coffee", "GBP"), default)).ShouldBe(25_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task Capturing_more_than_authorized_is_refused()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = (await h.Send<AuthorizeCardCommand, Guid>(Auth(customer, 40_00))).Value;

        (await h.Send<CaptureCardCommand, Unit>(new(id, 41_00, Guid.NewGuid().ToString()))).Error.Code.ShouldBe("card.capture_too_large");
    }

    [Fact]
    public async Task Settling_moves_the_merchant_balance_to_clearing()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = (await h.Send<AuthorizeCardCommand, Guid>(Auth(customer, 40_00))).Value;
        await h.Send<CaptureCardCommand, Unit>(new(id, 40_00, Guid.NewGuid().ToString()));

        (await h.Send<SettleCardCommand, Unit>(new(id, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        (await h.Journals.BalanceAsync(AccountCode.Merchant("uk", "coffee", "GBP"), default)).ShouldBe(0);
        (await Load(h, id))!.Status.ShouldBe(CardPaymentStatus.Settled);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task Reversing_before_capture_releases_the_whole_hold()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = (await h.Send<AuthorizeCardCommand, Guid>(Auth(customer, 40_00))).Value;

        (await h.Send<ReverseCardCommand, Unit>(new(id, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        (await h.Wallet(customer)).ShouldBe(100_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_captured_payment_cannot_be_reversed()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = (await h.Send<AuthorizeCardCommand, Guid>(Auth(customer, 40_00))).Value;
        await h.Send<CaptureCardCommand, Unit>(new(id, 40_00, Guid.NewGuid().ToString()));

        (await h.Send<ReverseCardCommand, Unit>(new(id, Guid.NewGuid().ToString()))).IsFailure.ShouldBeTrue();
        (await h.Wallet(customer)).ShouldBe(60_00);
    }

    [Fact]
    public async Task Refunding_a_capture_returns_the_money_once()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = (await h.Send<AuthorizeCardCommand, Guid>(Auth(customer, 40_00))).Value;
        await h.Send<CaptureCardCommand, Unit>(new(id, 40_00, Guid.NewGuid().ToString()));

        (await h.Send<RefundCardCommand, Unit>(new(id, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();
        (await h.Send<RefundCardCommand, Unit>(new(id, Guid.NewGuid().ToString()))).IsFailure.ShouldBeTrue();

        (await h.Wallet(customer)).ShouldBe(100_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task Authorizing_twice_with_the_same_key_holds_the_money_once()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var command = Auth(customer, 40_00, key: "k");

        var first = await h.Send<AuthorizeCardCommand, Guid>(command);
        var second = await h.Send<AuthorizeCardCommand, Guid>(command);

        second.Value.ShouldBe(first.Value);
        (await h.Wallet(customer)).ShouldBe(60_00);
    }
}
