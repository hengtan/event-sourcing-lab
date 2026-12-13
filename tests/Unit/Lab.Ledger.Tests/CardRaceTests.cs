using Lab.Application;
using Lab.EventSourcing;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Tests;

public class CardRaceTests
{
    private const int Iterations = 300;

    private static AuthorizeCardCommand Auth(Guid customer, long amount, string merchant) =>
        new(Harness.Tenant, customer, Harness.Ccy, amount, merchant, Guid.NewGuid().ToString());

    private static async Task<Result<TResult>> SendInOwnScope<TCommand, TResult>(Harness h, TCommand command)
        where TCommand : ICommand<TResult>
    {
        await using var scope = h.Sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, default);
    }

    private static async Task<CardPayment> Load(Harness h, Guid id) =>
        (await h.Sp.GetRequiredService<IAggregateRepository<CardPayment, Guid>>().LoadAsync(id, default))!;

    private static async Task<long> FromPostings(Harness h, string account) =>
        (await h.Journals.JournalsAsync(account, default)).SelectMany(j => j.Postings).Where(p => p.Account == account).Sum(p => p.Amount);

    [Fact]
    public async Task Capture_and_reverse_racing_never_touch_another_authorization_on_the_same_hold_account()
    {
        var h = new Harness();
        var merchant = "pump" + Guid.NewGuid().ToString("N")[..8];
        var leaks = 0;
        var captureWins = 0;
        var reverseWins = 0;
        for (var i = 0; i < Iterations; i++)
        {
            var customer = Guid.NewGuid();
            await h.Fund(customer, 100_00);
            var raced = (await h.Send<AuthorizeCardCommand, Guid>(Auth(customer, 40_00, merchant))).Value;
            var other = (await h.Send<AuthorizeCardCommand, Guid>(Auth(customer, 40_00, merchant))).Value;

            var capture = Task.Run(() => SendInOwnScope<CaptureCardCommand, Unit>(h, new CaptureCardCommand(raced, 30_00, Guid.NewGuid().ToString())));
            var reverse = Task.Run(() => SendInOwnScope<ReverseCardCommand, Unit>(h, new ReverseCardCommand(raced, Guid.NewGuid().ToString())));
            await Task.WhenAll(capture, reverse);
            var captured = await capture;
            var reversed = await reverse;

            var wallet = await h.Wallet(customer);
            var held = await h.Journals.BalanceAsync(AccountCode.Hold(Harness.Tenant, customer, Harness.Ccy), default);
            var payment = await Load(h, raced);
            var expectedWallet = payment.Status == CardPaymentStatus.Captured ? 30_00 : 60_00;
            if (held != 40_00 || wallet != expectedWallet || (captured.IsSuccess && reversed.IsSuccess))
            {
                leaks++;
                continue;
            }

            if (captured.IsSuccess)
            {
                captureWins++;
                payment.Status.ShouldBe(CardPaymentStatus.Captured);
                payment.Captured.ShouldBe(30_00);
            }
            else
            {
                reverseWins++;
                reversed.IsSuccess.ShouldBeTrue();
                payment.Status.ShouldBe(CardPaymentStatus.Reversed);
            }

            (await Load(h, other)).Status.ShouldBe(CardPaymentStatus.Authorized);
            (await FromPostings(h, AccountCode.Wallet(Harness.Tenant, customer, Harness.Ccy))).ShouldBe(wallet);
            (await FromPostings(h, AccountCode.Hold(Harness.Tenant, customer, Harness.Ccy))).ShouldBe(held);
        }

        leaks.ShouldBe(0, $"{leaks} of {Iterations} races moved money that belonged to the other authorization");
        (captureWins + reverseWins).ShouldBe(Iterations);
        (await h.Journals.BalanceAsync(AccountCode.Merchant(Harness.Tenant, merchant, Harness.Ccy), default)).ShouldBe(captureWins * 30_00L);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task Capture_and_reverse_book_under_one_close_reference()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var captured = (await h.Send<AuthorizeCardCommand, Guid>(Auth(customer, 40_00, "coffee"))).Value;
        var reversed = (await h.Send<AuthorizeCardCommand, Guid>(Auth(customer, 40_00, "coffee"))).Value;

        (await h.Send<CaptureCardCommand, Unit>(new CaptureCardCommand(captured, 30_00, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();
        (await h.Send<ReverseCardCommand, Unit>(new ReverseCardCommand(reversed, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        (await h.Journals.ByReferenceAsync(Harness.Tenant, Books.CardCloseReference(captured), default)).ShouldNotBeNull();
        (await h.Journals.ByReferenceAsync(Harness.Tenant, Books.CardCloseReference(reversed), default)).ShouldNotBeNull();
        foreach (var legacy in Books.LegacyCardCloseReferences(captured).Concat(Books.LegacyCardCloseReferences(reversed)))
        {
            (await h.Journals.ByReferenceAsync(Harness.Tenant, legacy, default)).ShouldBeNull();
        }
    }

    [Fact]
    public async Task A_capture_booked_under_the_old_reference_whose_event_never_landed_is_adopted_and_not_closed_again()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = (await h.Send<AuthorizeCardCommand, Guid>(Auth(customer, 40_00, "coffee"))).Value;
        await h.Send<AuthorizeCardCommand, Guid>(Auth(customer, 40_00, "coffee"));
        var payment = await Load(h, id);
        var lines = Books.Capture(payment, 30_00, 0, h.Time.GetUtcNow()).Value;
        var legacy = Journal.Create($"card:{id}:capture", lines.TenantId, lines.Currency, lines.Memo, lines.At, lines.Postings).Value;
        (await h.Journals.PostAsync(legacy, default)).IsSuccess.ShouldBeTrue();

        (await h.Send<ReverseCardCommand, Unit>(new ReverseCardCommand(id, Guid.NewGuid().ToString()))).Error.Code.ShouldBe("card.already_closed");
        (await h.Send<CaptureCardCommand, Unit>(new CaptureCardCommand(id, 30_00, Guid.NewGuid().ToString()))).Error.Code.ShouldBe("card.wrong_state");

        var adopted = await Load(h, id);
        adopted.Status.ShouldBe(CardPaymentStatus.Captured);
        adopted.Captured.ShouldBe(30_00);
        (await h.Wallet(customer)).ShouldBe(30_00);
        (await h.Journals.BalanceAsync(AccountCode.Hold(Harness.Tenant, customer, Harness.Ccy), default)).ShouldBe(40_00);
        (await h.Journals.ByReferenceAsync(Harness.Tenant, Books.CardCloseReference(id), default)).ShouldBeNull();
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_retried_capture_after_an_old_reference_capture_answers_success_without_moving_money_again()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = (await h.Send<AuthorizeCardCommand, Guid>(Auth(customer, 40_00, "coffee"))).Value;
        var payment = await Load(h, id);
        var lines = Books.Capture(payment, 25_00, 0, h.Time.GetUtcNow()).Value;
        (await h.Journals.PostAsync(Journal.Create($"card:{id}:capture", lines.TenantId, lines.Currency, lines.Memo, lines.At, lines.Postings).Value, default)).IsSuccess.ShouldBeTrue();

        (await h.Send<CaptureCardCommand, Unit>(new CaptureCardCommand(id, 25_00, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        (await h.Wallet(customer)).ShouldBe(75_00);
        (await h.Journals.BalanceAsync(AccountCode.Merchant(Harness.Tenant, "coffee", Harness.Ccy), default)).ShouldBe(25_00);
        (await Load(h, id)).Status.ShouldBe(CardPaymentStatus.Captured);
    }

    [Fact]
    public void Captured_and_reversed_streams_written_before_the_change_replay_to_the_same_state()
    {
        var at = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
        var id = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var authorized = new CardAuthorized(Guid.NewGuid(), at, id, customer, "uk", "GBP", 40_00, "coffee");

        var captured = CardPayment.FromHistory([authorized, new CardCaptured(Guid.NewGuid(), at, 30_00), new CardSettled(Guid.NewGuid(), at)]);
        var reversed = CardPayment.FromHistory([authorized, new CardReversed(Guid.NewGuid(), at)]);

        captured.Status.ShouldBe(CardPaymentStatus.Settled);
        captured.Captured.ShouldBe(30_00);
        captured.Authorized.ShouldBe(40_00);
        reversed.Status.ShouldBe(CardPaymentStatus.Reversed);
        reversed.Version.ShouldBe(1);
    }
}
