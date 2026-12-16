using Lab.EventSourcing;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.SharedKernel;
using Lab.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Tests;

public class FundHoldStateTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);

    private static FundHold Placed(long amount = 100_00, int minutes = 10)
    {
        var hold = FundHold.Place(Guid.NewGuid(), Guid.NewGuid(), "uk", Money.Of(amount, Currency.GBP), "hotel", T0.AddMinutes(minutes), T0).Value;
        hold.MarkCommitted();
        return hold;
    }

    [Theory]
    [InlineData(0, 10, "hotel", "fund_hold.invalid_amount")]
    [InlineData(-5, 10, "hotel", "fund_hold.invalid_amount")]
    [InlineData(100, 0, "hotel", "fund_hold.invalid_expiry")]
    [InlineData(100, -1, "hotel", "fund_hold.invalid_expiry")]
    [InlineData(100, 30 * 24 * 60 + 1, "hotel", "fund_hold.invalid_expiry")]
    [InlineData(100, 10, "ho:tel", "fund_hold.invalid")]
    [InlineData(100, 10, " ", "fund_hold.invalid")]
    public void Placing_refuses_what_is_not_a_hold(long amount, int minutes, string merchant, string code) =>
        FundHold.Place(Guid.NewGuid(), Guid.NewGuid(), "uk", Money.Of(amount, Currency.GBP), merchant, T0.AddMinutes(minutes), T0).Error.Code.ShouldBe(code);

    [Fact]
    public void A_partial_capture_takes_part_and_frees_the_rest()
    {
        var hold = Placed();

        hold.Capture(30_00, T0.AddMinutes(1)).IsSuccess.ShouldBeTrue();

        hold.Status.ShouldBe(FundHoldStatus.Captured);
        hold.Captured.ShouldBe(30_00);
        hold.Released.ShouldBe(70_00);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(100_01L)]
    public void A_capture_must_be_positive_and_at_most_the_hold(long amount) =>
        Placed().Capture(amount, T0.AddMinutes(1)).Error.Code.ShouldBe("fund_hold.capture_too_large");

    [Fact]
    public void Capturing_at_or_after_the_deadline_is_refused_as_expired_even_before_the_worker_runs()
    {
        var hold = Placed();

        hold.Capture(10_00, T0.AddMinutes(10)).Error.Code.ShouldBe("fund_hold.expired");
        hold.Capture(10_00, T0.AddMinutes(11)).Error.Code.ShouldBe("fund_hold.expired");
        hold.Status.ShouldBe(FundHoldStatus.Active);
    }

    [Fact]
    public void An_expired_hold_cannot_be_captured_released_or_expired_again()
    {
        var hold = Placed();
        hold.Expire(T0.AddMinutes(10)).IsSuccess.ShouldBeTrue();

        hold.Status.ShouldBe(FundHoldStatus.Expired);
        hold.Released.ShouldBe(100_00);
        hold.Capture(1, T0.AddMinutes(5)).Error.Code.ShouldBe("fund_hold.expired");
        hold.Release(T0.AddMinutes(11)).Error.Code.ShouldBe("fund_hold.wrong_state");
        hold.Expire(T0.AddMinutes(11)).Error.Code.ShouldBe("fund_hold.wrong_state");
    }

    [Fact]
    public void Expiring_before_the_deadline_is_refused()
    {
        var hold = Placed();

        hold.Expire(T0.AddMinutes(9)).Error.Code.ShouldBe("fund_hold.not_due");
        hold.IsDue(T0.AddMinutes(9)).ShouldBeFalse();
        hold.IsDue(T0.AddMinutes(10)).ShouldBeTrue();
    }

    [Fact]
    public void A_closed_hold_takes_no_second_close()
    {
        var released = Placed();
        released.Release(T0.AddMinutes(1)).IsSuccess.ShouldBeTrue();
        released.Capture(1, T0.AddMinutes(2)).Error.Code.ShouldBe("fund_hold.wrong_state");

        var captured = Placed();
        captured.Capture(1, T0.AddMinutes(1)).IsSuccess.ShouldBeTrue();
        captured.Release(T0.AddMinutes(2)).Error.Code.ShouldBe("fund_hold.wrong_state");
        captured.Expire(T0.AddMinutes(20)).Error.Code.ShouldBe("fund_hold.wrong_state");
    }

    [Fact]
    public void Replaying_the_stream_gives_back_the_same_hold()
    {
        var hold = FundHold.Place(Guid.NewGuid(), Guid.NewGuid(), "uk", Money.Of(80_00, Currency.GBP), "hotel", T0.AddMinutes(10), T0).Value;
        hold.Capture(55_00, T0.AddMinutes(3)).IsSuccess.ShouldBeTrue();

        var replayed = FundHold.FromHistory(hold.UncommittedEvents);

        replayed.Id.ShouldBe(hold.Id);
        replayed.CustomerId.ShouldBe(hold.CustomerId);
        replayed.Status.ShouldBe(FundHoldStatus.Captured);
        replayed.Captured.ShouldBe(55_00);
        replayed.Released.ShouldBe(25_00);
        replayed.ExpiresAt.ShouldBe(T0.AddMinutes(10));
        replayed.PlacedAt.ShouldBe(T0);
        replayed.Version.ShouldBe(1);
    }
}

public class FundHoldFlowTests
{
    private const int TenMinutes = 600;

    private static PlaceFundHoldCommand Place(Guid customer, long amount, string? key = null, int seconds = TenMinutes) =>
        new(Harness.Tenant, customer, Harness.Ccy, amount, "hotel", seconds, key ?? Guid.NewGuid().ToString());

    private static Task<long> Held(Harness h, Guid customer) => h.Journals.BalanceAsync(AccountCode.Hold(Harness.Tenant, customer, Harness.Ccy), default);

    private static Task<long> Merchant(Harness h) => h.Journals.BalanceAsync(AccountCode.Merchant(Harness.Tenant, "hotel", Harness.Ccy), default);

    private static async Task<FundHold> Load(Harness h, Guid id) =>
        (await h.Sp.GetRequiredService<IAggregateRepository<FundHold, Guid>>().LoadAsync(id, default))!;

    private static InMemoryFundHoldSchedule Schedule(Harness h) => h.Sp.GetRequiredService<InMemoryFundHoldSchedule>();

    private static Task<int> RunWorker(Harness h) =>
        h.Sp.CreateScope().ServiceProvider.GetRequiredService<FundHoldExpiry>().RunOnceAsync(default);

    [Fact]
    public async Task Placing_a_hold_takes_it_out_of_the_available_balance_without_spending_it()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);

        var id = (await h.Send<PlaceFundHoldCommand, Guid>(Place(customer, 40_00))).Value;

        (await h.Wallet(customer)).ShouldBe(60_00);
        (await Held(h, customer)).ShouldBe(40_00);
        var wallet = await h.Sp.GetRequiredService<ILedgerQueries>().WalletAsync(Harness.Tenant, customer, Harness.Ccy, default);
        wallet.BalanceMinor.ShouldBe(60_00);
        wallet.HeldMinor.ShouldBe(40_00);
        (await Load(h, id)).ExpiresAt.ShouldBe(h.Time.GetUtcNow().AddSeconds(TenMinutes));
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_hold_larger_than_the_available_balance_is_refused_and_leaves_nothing_to_expire()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 30_00);
        await h.Send<PlaceFundHoldCommand, Guid>(Place(customer, 20_00));
        var key = Guid.NewGuid().ToString();

        var result = await h.Send<PlaceFundHoldCommand, Guid>(Place(customer, 20_00, key));

        result.Error.Code.ShouldBe("ledger.insufficient_funds");
        (await h.Wallet(customer)).ShouldBe(10_00);
        Schedule(h).OutcomeOf(FundHoldIds.For(Harness.Tenant, key)).ShouldBe(FundHoldOutcomes.NeverPlaced);
    }

    [Fact]
    public async Task Concurrent_holds_never_take_the_available_balance_below_zero()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => h.Send<PlaceFundHoldCommand, Guid>(Place(customer, 30_00)))));

        results.Count(r => r.IsSuccess).ShouldBe(3);
        (await h.Wallet(customer)).ShouldBe(10_00);
        (await Held(h, customer)).ShouldBe(90_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_partial_capture_pays_the_merchant_and_returns_the_rest_to_the_wallet()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = (await h.Send<PlaceFundHoldCommand, Guid>(Place(customer, 80_00))).Value;

        (await h.Send<CaptureFundHoldCommand, Unit>(new(id, 55_00, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        (await h.Wallet(customer)).ShouldBe(45_00);
        (await Held(h, customer)).ShouldBe(0);
        (await Merchant(h)).ShouldBe(55_00);
        (await Load(h, id)).Released.ShouldBe(25_00);
        Schedule(h).OutcomeOf(id).ShouldBe(FundHoldOutcomes.Captured);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task Capturing_more_than_the_hold_is_refused_and_moves_nothing()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = (await h.Send<PlaceFundHoldCommand, Guid>(Place(customer, 40_00))).Value;

        (await h.Send<CaptureFundHoldCommand, Unit>(new(id, 40_01, Guid.NewGuid().ToString()))).Error.Code.ShouldBe("fund_hold.capture_too_large");

        (await Held(h, customer)).ShouldBe(40_00);
        (await Merchant(h)).ShouldBe(0);
    }

    [Fact]
    public async Task Releasing_gives_the_whole_hold_back()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = (await h.Send<PlaceFundHoldCommand, Guid>(Place(customer, 40_00))).Value;

        (await h.Send<ReleaseFundHoldCommand, Unit>(new(id, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        (await h.Wallet(customer)).ShouldBe(100_00);
        (await Held(h, customer)).ShouldBe(0);
        (await Load(h, id)).Status.ShouldBe(FundHoldStatus.Released);
    }

    [Fact]
    public async Task The_worker_expires_a_due_hold_once_and_emits_the_expiry_event()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = (await h.Send<PlaceFundHoldCommand, Guid>(Place(customer, 40_00))).Value;

        h.Time.Advance(TimeSpan.FromSeconds(TenMinutes - 1));
        (await RunWorker(h)).ShouldBe(0);
        (await Held(h, customer)).ShouldBe(40_00);

        h.Time.Advance(TimeSpan.FromSeconds(1));
        (await RunWorker(h)).ShouldBe(1);
        (await RunWorker(h)).ShouldBe(0);

        (await h.Wallet(customer)).ShouldBe(100_00);
        (await Held(h, customer)).ShouldBe(0);
        var events = await h.Sp.GetRequiredService<IEventStore>().ReadStreamAsync(StreamId.For(Lab.Ledger.Application.ServiceCollectionExtensions.FundHoldCategory, id), 0, default);
        events.Select(e => e.Data.GetType()).ShouldBe([typeof(FundHoldPlaced), typeof(FundHoldExpired)]);
        Schedule(h).OutcomeOf(id).ShouldBe(FundHoldOutcomes.Expired);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task Capturing_after_expiry_is_refused_with_a_clear_error_before_and_after_the_worker()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = (await h.Send<PlaceFundHoldCommand, Guid>(Place(customer, 40_00))).Value;
        h.Time.Advance(TimeSpan.FromSeconds(TenMinutes));

        (await h.Send<CaptureFundHoldCommand, Unit>(new(id, 10_00, Guid.NewGuid().ToString()))).Error.Code.ShouldBe("fund_hold.expired");
        await RunWorker(h);
        (await h.Send<CaptureFundHoldCommand, Unit>(new(id, 10_00, Guid.NewGuid().ToString()))).Error.Code.ShouldBe("fund_hold.expired");

        (await Merchant(h)).ShouldBe(0);
        (await h.Wallet(customer)).ShouldBe(100_00);
    }

    [Fact]
    public async Task Repeating_a_placement_with_the_same_key_holds_the_money_once_even_with_a_cold_idempotency_cache()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var handlers = h.Sp.CreateScope().ServiceProvider.GetRequiredService<FundHoldHandlers>();
        var key = Guid.NewGuid().ToString();

        var first = await handlers.HandleAsync(Place(customer, 40_00, key), default);
        var again = await handlers.HandleAsync(Place(customer, 40_00, key), default);
        var other = await handlers.HandleAsync(Place(customer, 41_00, key), default);

        again.Value.ShouldBe(first.Value);
        other.Error.Code.ShouldBe("idempotency.key_reuse");
        (await Held(h, customer)).ShouldBe(40_00);
    }

    [Fact]
    public async Task Repeating_a_step_with_the_same_key_replays_the_answer_and_moves_money_once()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var key = Guid.NewGuid().ToString();
        var id = (await h.Send<PlaceFundHoldCommand, Guid>(Place(customer, 40_00, key))).Value;
        (await h.Send<PlaceFundHoldCommand, Guid>(Place(customer, 40_00, key))).Value.ShouldBe(id);
        var capture = Guid.NewGuid().ToString();

        (await h.Send<CaptureFundHoldCommand, Unit>(new(id, 15_00, capture))).IsSuccess.ShouldBeTrue();
        (await h.Send<CaptureFundHoldCommand, Unit>(new(id, 15_00, capture))).IsSuccess.ShouldBeTrue();

        (await Merchant(h)).ShouldBe(15_00);
        (await h.Wallet(customer)).ShouldBe(85_00);
    }

    [Fact]
    public async Task A_placement_that_died_after_the_money_but_before_the_event_is_rebuilt_and_expired_from_the_schedule()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = Guid.NewGuid();
        var now = h.Time.GetUtcNow();
        var orphan = FundHold.Place(id, customer, Harness.Tenant, Money.Of(40_00, Currency.GBP), "hotel", now.AddMinutes(10), now).Value;
        await Schedule(h).ScheduleAsync(new FundHoldDue(id, Harness.Tenant, customer, Harness.Ccy, 40_00, "hotel", now, now.AddMinutes(10)), default);
        (await h.Journals.PostAsync(Books.PlaceHold(orphan, now).Value, default)).IsSuccess.ShouldBeTrue();
        (await h.Wallet(customer)).ShouldBe(60_00);

        h.Time.Advance(TimeSpan.FromMinutes(10));
        (await RunWorker(h)).ShouldBe(1);

        (await Load(h, id)).Status.ShouldBe(FundHoldStatus.Expired);
        (await h.Wallet(customer)).ShouldBe(100_00);
        (await Held(h, customer)).ShouldBe(0);
    }

    [Fact]
    public async Task A_capture_that_won_the_book_but_died_before_its_event_is_recorded_by_the_worker_not_expired()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = (await h.Send<PlaceFundHoldCommand, Guid>(Place(customer, 40_00))).Value;
        var hold = await Load(h, id);
        h.Time.Advance(TimeSpan.FromMinutes(5));
        (await h.Journals.PostAsync(Books.CaptureHold(hold, 25_00, h.Time.GetUtcNow()).Value, default)).IsSuccess.ShouldBeTrue();

        h.Time.Advance(TimeSpan.FromMinutes(5));
        (await RunWorker(h)).ShouldBe(0);

        var after = await Load(h, id);
        after.Status.ShouldBe(FundHoldStatus.Captured);
        after.Captured.ShouldBe(25_00);
        (await Merchant(h)).ShouldBe(25_00);
        (await h.Wallet(customer)).ShouldBe(75_00);
        (await Held(h, customer)).ShouldBe(0);
        Schedule(h).OutcomeOf(id).ShouldBe(FundHoldOutcomes.Captured);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_due_row_whose_money_never_moved_is_closed_and_a_late_placement_reopens_it()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = Guid.NewGuid();
        var now = h.Time.GetUtcNow();
        await Schedule(h).ScheduleAsync(new FundHoldDue(id, Harness.Tenant, customer, Harness.Ccy, 40_00, "hotel", now, now.AddMinutes(10)), default);
        h.Time.Advance(TimeSpan.FromMinutes(10));

        await RunWorker(h);
        Schedule(h).OutcomeOf(id).ShouldBe(FundHoldOutcomes.NeverPlaced);

        await Schedule(h).ReopenAsync(id, default);
        Schedule(h).OutcomeOf(id).ShouldBeNull();
    }

    [Fact]
    public async Task Capture_and_expiry_racing_on_the_same_hold_have_exactly_one_winner_every_time()
    {
        const int Iterations = 300;
        var h = new Harness();
        var start = h.Time.GetUtcNow();
        var captureWins = 0;
        var expiryWins = 0;
        for (var i = 0; i < Iterations; i++)
        {
            var customer = Guid.NewGuid();
            await h.Fund(customer, 100_00);
            var id = (await h.Send<PlaceFundHoldCommand, Guid>(Place(customer, 40_00))).Value;
            var (capturer, expirer) = Racers(h, start.AddSeconds(TenMinutes - 1), start.AddSeconds(TenMinutes + 1));
            var due = new FundHoldDue(id, Harness.Tenant, customer, Harness.Ccy, 40_00, "hotel", start, start.AddSeconds(TenMinutes));

            var capture = Task.Run(() => capturer.HandleAsync(new CaptureFundHoldCommand(id, 30_00, Guid.NewGuid().ToString()), default));
            var expiry = Task.Run(() => expirer.ProcessAsync(due, default));
            await Task.WhenAll(capture, expiry);
            var captured = await capture;
            var ended = await expiry;

            var hold = await Load(h, id);
            (await Held(h, customer)).ShouldBe(0);
            if (captured.IsSuccess)
            {
                captureWins++;
                hold.Status.ShouldBe(FundHoldStatus.Captured);
                (await h.Wallet(customer)).ShouldBe(70_00);
                ended.ShouldBe(FundHoldOutcomes.Captured);
            }
            else
            {
                expiryWins++;
                captured.Error.Code.ShouldBeOneOf("fund_hold.expired", "fund_hold.already_closed", "fund_hold.wrong_state");
                hold.Status.ShouldBe(FundHoldStatus.Expired);
                (await h.Wallet(customer)).ShouldBe(100_00);
            }
        }

        (captureWins + expiryWins).ShouldBe(Iterations);
        (await Merchant(h)).ShouldBe(captureWins * 30_00L);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task Release_and_expiry_racing_return_the_money_exactly_once()
    {
        const int Iterations = 200;
        var h = new Harness();
        var start = h.Time.GetUtcNow();
        for (var i = 0; i < Iterations; i++)
        {
            var customer = Guid.NewGuid();
            await h.Fund(customer, 100_00);
            var id = (await h.Send<PlaceFundHoldCommand, Guid>(Place(customer, 40_00))).Value;
            var (releaser, expirer) = Racers(h, start.AddSeconds(TenMinutes + 1), start.AddSeconds(TenMinutes + 1));
            var due = new FundHoldDue(id, Harness.Tenant, customer, Harness.Ccy, 40_00, "hotel", start, start.AddSeconds(TenMinutes));

            var release = Task.Run(() => releaser.HandleAsync(new ReleaseFundHoldCommand(id, Guid.NewGuid().ToString()), default));
            var expiry = Task.Run(() => expirer.ProcessAsync(due, default));
            await Task.WhenAll(release, expiry);

            (await Load(h, id)).Status.ShouldBeOneOf(FundHoldStatus.Released, FundHoldStatus.Expired);
            (await h.Wallet(customer)).ShouldBe(100_00);
            (await Held(h, customer)).ShouldBe(0);
        }

        (await h.Balanced()).ShouldBeTrue();
    }

    private static (FundHoldHandlers Handlers, FundHoldExpiry Expiry) Racers(Harness h, DateTimeOffset handlerNow, DateTimeOffset workerNow)
    {
        var a = h.Sp.CreateScope().ServiceProvider;
        var b = h.Sp.CreateScope().ServiceProvider;
        var handlers = new FundHoldHandlers(
            a.GetRequiredService<LedgerExecutor<FundHold>>(), a.GetRequiredService<IAggregateRepository<FundHold, Guid>>(),
            a.GetRequiredService<IJournalStore>(), a.GetRequiredService<IFundHoldSchedule>(), a.GetRequiredService<TenantCatalog>(), new FakeTime(handlerNow),
            a.GetRequiredService<KeyedEffects>());
        var expiry = new FundHoldExpiry(
            b.GetRequiredService<LedgerExecutor<FundHold>>(), b.GetRequiredService<IAggregateRepository<FundHold, Guid>>(),
            b.GetRequiredService<IJournalStore>(), b.GetRequiredService<IFundHoldSchedule>(), new FakeTime(workerNow), NoFaultPoint.Instance);
        return (handlers, expiry);
    }
}
