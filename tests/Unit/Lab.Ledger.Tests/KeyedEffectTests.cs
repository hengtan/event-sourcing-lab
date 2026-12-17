using Lab.Banking;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;
using LedgerServices = Lab.Ledger.Application.ServiceCollectionExtensions;

namespace Lab.Ledger.Tests;

/// <summary>
/// A keyed step that was applied and never answered: the process is gone, its idempotency cache with it, and the same key comes back to a
/// new process. The step finds its own event in the stream and answers the success it owed without applying anything again, while any other
/// key that comes after the event gets the refusal the state deserves. The answer is the aggregate as that event left it, whatever happened afterwards.
/// </summary>
public class KeyedEffectTests
{
    private const string Key = "the-key-that-never-got-its-answer";

    private sealed record Step(StreamId Stream, Func<Harness, string, Task<Result<Unit>>> Send);

    private static async Task<Guid> AuthorizedAsync(Harness h, Guid customer)
    {
        await h.Fund(customer, 100_00);
        return (await h.Send<AuthorizeCardCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 40_00, "coffee", Guid.NewGuid().ToString()))).Value;
    }

    private static async Task<Guid> CapturedAsync(Harness h, Guid customer)
    {
        var id = await AuthorizedAsync(h, customer);
        (await h.Send<CaptureCardCommand, Unit>(new(id, 25_00, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();
        return id;
    }

    private static async Task<Guid> PlacedAsync(Harness h, Guid customer)
    {
        await h.Fund(customer, 100_00);
        return (await h.Send<PlaceFundHoldCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 40_00, "hotel", 600, Guid.NewGuid().ToString()))).Value;
    }

    private static async Task<Guid> ActiveDepositAsync(Harness h, Guid customer)
    {
        await h.Fund(customer, 2_000_00);
        return (await h.Send<OpenDepositCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 1_000_00, 30, 250, "acme", Guid.NewGuid().ToString()))).Value;
    }

    /// <summary>A deposit whose opening died right after its first event: opened, never funded.</summary>
    private static async Task<Guid> OpenedDepositAsync(Harness h, Guid customer, string? cause = null)
    {
        var deposit = TermDeposit.Open(Guid.NewGuid(), customer, Harness.Tenant, Harness.Ccy, 1_000_00, 30, 250, "acme", h.Time.GetUtcNow()).Value;
        await h.Sp.GetRequiredService<IAggregateRepository<TermDeposit, Guid>>().SaveAsync(deposit, new EventMetadata(CausationId: cause), default);
        return deposit.Id;
    }

    private static readonly Dictionary<string, Func<Harness, Guid, Task<Step>>> Steps = new()
    {
        ["captureCard"] = async (h, customer) =>
        {
            var id = await AuthorizedAsync(h, customer);
            return new(StreamId.For(LedgerServices.CardCategory, id), (p, key) => p.Send<CaptureCardCommand, Unit>(new(id, 25_00, key)));
        },
        ["reverseCard"] = async (h, customer) =>
        {
            var id = await AuthorizedAsync(h, customer);
            return new(StreamId.For(LedgerServices.CardCategory, id), (p, key) => p.Send<ReverseCardCommand, Unit>(new(id, key)));
        },
        ["settleCard"] = async (h, customer) =>
        {
            var id = await CapturedAsync(h, customer);
            return new(StreamId.For(LedgerServices.CardCategory, id), (p, key) => p.Send<SettleCardCommand, Unit>(new(id, key)));
        },
        ["refundCard"] = async (h, customer) =>
        {
            var id = await CapturedAsync(h, customer);
            return new(StreamId.For(LedgerServices.CardCategory, id), (p, key) => p.Send<RefundCardCommand, Unit>(new(id, key)));
        },
        ["redeemDeposit"] = async (h, customer) =>
        {
            var id = await ActiveDepositAsync(h, customer);
            return new(StreamId.For(LedgerServices.DepositCategory, id), (p, key) => p.Send<RedeemDepositCommand, Unit>(new(id, key)));
        },
        ["cancelDeposit"] = async (h, customer) =>
        {
            var id = await OpenedDepositAsync(h, customer);
            return new(StreamId.For(LedgerServices.DepositCategory, id), (p, key) => p.Send<CancelDepositCommand, Unit>(new(id, key)));
        },
        ["captureFundHold"] = async (h, customer) =>
        {
            var id = await PlacedAsync(h, customer);
            return new(StreamId.For(LedgerServices.FundHoldCategory, id), (p, key) => p.Send<CaptureFundHoldCommand, Unit>(new(id, 25_00, key)));
        },
        ["releaseFundHold"] = async (h, customer) =>
        {
            var id = await PlacedAsync(h, customer);
            return new(StreamId.For(LedgerServices.FundHoldCategory, id), (p, key) => p.Send<ReleaseFundHoldCommand, Unit>(new(id, key)));
        },
    };

    public static TheoryData<string, string> StepsAndTheirRefusal() => new()
    {
        { "captureCard", "card.wrong_state" },
        { "reverseCard", "card.wrong_state" },
        { "settleCard", "card.wrong_state" },
        { "refundCard", "card.wrong_state" },
        { "redeemDeposit", "deposit.wrong_state" },
        { "cancelDeposit", "deposit.wrong_state" },
        { "captureFundHold", "fund_hold.wrong_state" },
        { "releaseFundHold", "fund_hold.wrong_state" },
    };

    /// <summary>The steps that move money under a reference of their own, so a crash can leave their journal in the book without their event.</summary>
    public static TheoryData<string> StepsWithAJournal() =>
        ["captureCard", "reverseCard", "settleCard", "refundCard", "redeemDeposit", "captureFundHold", "releaseFundHold"];

    private static async Task<int> CountAsync(Harness h, StreamId stream) =>
        (await h.Sp.GetRequiredService<IEventStore>().ReadStreamAsync(stream, 0, default)).Count;

    [Theory]
    [MemberData(nameof(StepsAndTheirRefusal))]
    public async Task A_step_applied_by_a_process_that_died_before_answering_is_a_success_for_its_own_key_and_a_refusal_for_any_other(string name, string refusal)
    {
        var before = new Harness();
        var customer = Guid.NewGuid();
        var step = await Steps[name](before, customer);
        (await step.Send(before, Key)).IsSuccess.ShouldBeTrue();
        var events = await CountAsync(before, step.Stream);
        var balances = await before.Journals.BalancesAsync(Harness.Tenant, default);

        var after = before.Restart();
        var retried = await step.Send(after, Key);
        var again = await step.Send(after.Restart(), Key);
        var other = await step.Send(after.Restart(), Guid.NewGuid().ToString());

        retried.IsSuccess.ShouldBeTrue(retried.IsFailure ? retried.Error.Code : null);
        again.IsSuccess.ShouldBeTrue(again.IsFailure ? again.Error.Code : null);
        other.IsFailure.ShouldBeTrue();
        other.Error.Code.ShouldBe(refusal);
        (await CountAsync(after, step.Stream)).ShouldBe(events);
        (await after.Journals.BalancesAsync(Harness.Tenant, default)).ShouldBe(balances);
        (await after.Balanced()).ShouldBeTrue();
    }

    /// <summary>Stops the first command that reaches <paramref name="at"/>: for good when nothing opens it, or until the test opens it.</summary>
    private sealed class Stop(LedgerFaultPoint at, bool crash) : IFaultPoint
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Open { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask ReachAsync(LedgerFaultPoint point, Guid aggregateId, CancellationToken ct)
        {
            if (point != at || !Reached.TrySetResult())
            {
                return;
            }

            if (crash)
            {
                throw new InvalidOperationException($"the process died at {point}");
            }

            await Open.Task;
        }
    }

    /// <summary>
    /// The window this design leaves open on purpose, pinned so that it cannot widen unnoticed. A key posts its journal and dies before its
    /// event. Until somebody records that event, another key asking for the same lines gets the book's Duplicate, records the event under
    /// its own key and answers 200: the money moved once, by the key that died, and two different requests now hold a success for it. In
    /// memory nothing remembers that the dead key posted the journal, so its own retry is refused. See the table in docs/LEDGER.md.
    /// </summary>
    [Theory]
    [MemberData(nameof(StepsWithAJournal))]
    public async Task Another_key_asking_for_the_same_lines_while_a_dead_keys_journal_waits_for_its_event_gets_a_success_and_moves_nothing(string name)
    {
        var setup = new Harness();
        var customer = Guid.NewGuid();
        var step = await Steps[name](setup, customer);
        var crash = new Stop(LedgerFaultPoint.AfterJournalPost, crash: true);

        await Should.ThrowAsync<InvalidOperationException>(() => step.Send(setup.Restart(crash), Key));
        var events = await CountAsync(setup, step.Stream);
        var balances = await setup.Journals.BalancesAsync(Harness.Tenant, default);

        var another = await step.Send(setup.Restart(), "another-key");
        var deadKeysRetry = await step.Send(setup.Restart(), Key);

        another.IsSuccess.ShouldBeTrue(another.IsFailure ? another.Error.Code : null);
        deadKeysRetry.IsFailure.ShouldBeTrue();
        deadKeysRetry.Error.Code.ShouldEndWith(".wrong_state");
        (await CountAsync(setup, step.Stream)).ShouldBe(events + 1);
        (await setup.Journals.BalancesAsync(Harness.Tenant, default)).ShouldBe(balances);
        (await setup.Balanced()).ShouldBeTrue();
    }

    /// <summary>
    /// Two captures of the same amount under different keys, both past the book and both waiting to append. The first appends; the second
    /// finds the payment captured. The book only answered the second with Duplicate, so it never moved money and is refused, while the
    /// first, whose lines the book inserted, is the success.
    /// </summary>
    [Fact]
    public async Task Of_two_captures_that_reach_the_book_the_one_that_only_got_a_duplicate_is_refused_when_the_other_appends_first()
    {
        var setup = new Harness();
        var customer = Guid.NewGuid();
        var id = await AuthorizedAsync(setup, customer);
        var first = new Stop(LedgerFaultPoint.BeforeEventAppend, crash: false);
        var second = new Stop(LedgerFaultPoint.BeforeEventAppend, crash: false);

        var moved = setup.Restart(first).Send<CaptureCardCommand, Unit>(new(id, 25_00, Key));
        await first.Reached.Task;
        var duplicate = setup.Restart(second).Send<CaptureCardCommand, Unit>(new(id, 25_00, "another-key"));
        await second.Reached.Task;
        first.Open.SetResult();
        var winner = await moved;
        second.Open.SetResult();
        var loser = await duplicate;

        winner.IsSuccess.ShouldBeTrue(winner.IsFailure ? winner.Error.Code : null);
        loser.IsFailure.ShouldBeTrue();
        loser.Error.Code.ShouldBe("card.wrong_state");
        (await setup.Wallet(customer)).ShouldBe(75_00);
        (await setup.Balanced()).ShouldBeTrue();
    }

    /// <summary>
    /// A redemption before maturity posts the early release, with the reward taken back, and dies before its event. The same key comes back
    /// after the term ended. The retry rebuilds the release the book holds instead of deciding again from the clock, which would be other
    /// lines under the same reference: it answers success, records the early redemption the book shows, and every later retry agrees.
    /// </summary>
    [Fact]
    public async Task A_redemption_that_died_after_its_early_release_and_is_retried_after_maturity_records_the_release_the_book_holds()
    {
        var setup = new Harness();
        var customer = Guid.NewGuid();
        var id = await ActiveDepositAsync(setup, customer);
        var wallet = await setup.Wallet(customer);
        var crash = new Stop(LedgerFaultPoint.AfterJournalPost, crash: true);
        await Should.ThrowAsync<InvalidOperationException>(() => setup.Restart(crash).Send<RedeemDepositCommand, Unit>(new(id, Key)));
        var early = await setup.Journals.ByReferenceAsync(Harness.Tenant, Books.DepositReleaseReference(id), default);

        setup.Time.Advance(TimeSpan.FromDays(31));
        var retried = await setup.Restart().Send<RedeemDepositCommand, Unit>(new(id, Key));
        var again = await setup.Restart().Send<RedeemDepositCommand, Unit>(new(id, Key));

        retried.IsSuccess.ShouldBeTrue(retried.IsFailure ? retried.Error.Code : null);
        again.IsSuccess.ShouldBeTrue(again.IsFailure ? again.Error.Code : null);
        var deposit = await setup.Sp.GetRequiredService<IAggregateRepository<TermDeposit, Guid>>().LoadAsync(id, default);
        deposit!.Status.ShouldBe(TermDepositStatus.Redeemed);
        var redeemed = (await setup.Sp.GetRequiredService<IEventStore>().ReadStreamAsync(StreamId.For(LedgerServices.DepositCategory, id), 0, default))
            .Select(e => e.Data).OfType<TermDepositRedeemed>().ShouldHaveSingleItem();
        redeemed.Early.ShouldBeTrue();
        redeemed.RewardClawedBack.ShouldBe(deposit.Reward);
        redeemed.OccurredAt.ShouldBe(early!.At);
        (await setup.Journals.BalanceAsync(AccountCode.TermDeposit(Harness.Tenant, customer, Harness.Ccy), default)).ShouldBe(0);
        (await setup.Wallet(customer)).ShouldBe(wallet + deposit.Principal - deposit.Reward);
        (await setup.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task The_same_key_asking_for_another_amount_does_not_take_the_capture_it_left_as_its_own()
    {
        var before = new Harness();
        var customer = Guid.NewGuid();
        var id = await AuthorizedAsync(before, customer);
        (await before.Send<CaptureCardCommand, Unit>(new(id, 25_00, Key))).IsSuccess.ShouldBeTrue();

        var other = await before.Restart().Send<CaptureCardCommand, Unit>(new(id, 30_00, Key));

        other.IsFailure.ShouldBeTrue();
        other.Error.Code.ShouldBe("card.wrong_state");
        (await before.Wallet(customer)).ShouldBe(75_00);
    }

    [Fact]
    public async Task A_keyed_answer_shows_the_aggregate_as_that_key_left_it_and_any_other_key_sees_it_as_it_stands()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        var id = await AuthorizedAsync(h, customer);
        (await h.Send<CaptureCardCommand, Unit>(new(id, 25_00, Key))).IsSuccess.ShouldBeTrue();
        (await h.Send<SettleCardCommand, Unit>(new(id, "the-settlement"))).IsSuccess.ShouldBeTrue();
        var queries = h.Restart().Sp.GetRequiredService<ILedgerQueries>();

        var asTheCaptureLeftIt = await queries.CardAsync(id, KeyedSteps.CaptureCard(25_00), Key, default);
        var asTheSettlementLeftIt = await queries.CardAsync(id, KeyedSteps.SettleCard, "the-settlement", default);
        var forAnotherKey = await queries.CardAsync(id, KeyedSteps.CaptureCard(25_00), "another-key", default);
        var forAnotherAmount = await queries.CardAsync(id, KeyedSteps.CaptureCard(30_00), Key, default);

        asTheCaptureLeftIt!.Status.ShouldBe("Captured");
        asTheCaptureLeftIt.CapturedMinor.ShouldBe(25_00);
        asTheSettlementLeftIt!.Status.ShouldBe("Settled");
        forAnotherKey!.Status.ShouldBe("Settled");
        forAnotherAmount!.Status.ShouldBe("Settled");
        (await queries.CardAsync(id, default)).ShouldBe(asTheSettlementLeftIt);
    }

    [Fact]
    public async Task A_deposit_opened_by_a_key_answers_active_to_that_key_after_it_was_redeemed()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 2_000_00);
        var id = (await h.Send<OpenDepositCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 1_000_00, 30, 250, "acme", Key))).Value;
        (await h.Send<RedeemDepositCommand, Unit>(new(id, "the-redemption"))).IsSuccess.ShouldBeTrue();
        var queries = h.Restart().Sp.GetRequiredService<ILedgerQueries>();

        (await queries.DepositAsync(id, KeyedSteps.OpenDeposit, Key, default))!.Status.ShouldBe("Active");
        (await queries.DepositAsync(id, KeyedSteps.RedeemDeposit, "the-redemption", default))!.Status.ShouldBe("Redeemed");
        (await queries.DepositAsync(id, KeyedSteps.AdvanceDeposit, "an-advance-that-found-nothing-to-do", default))!.Status.ShouldBe("Redeemed");
    }

    [Fact]
    public async Task A_payout_request_answers_as_its_own_events_left_it_after_the_bank_settled_the_payout()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        var id = (await h.Send<RequestPayoutCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 200_00, "GB29NWBK60161331926819", Key))).Value;
        (await h.Send<ApplyBankEventCommand, Unit>(new(BankEventTypes.Settled, id.ToString("N"), "tr_1", 200_00, Harness.Ccy, "the-bank-event"))).IsSuccess.ShouldBeTrue();
        var queries = h.Restart().Sp.GetRequiredService<ILedgerQueries>();

        (await queries.PayoutAsync(id, KeyedSteps.RequestPayout, Key, default))!.Status.ShouldBe("Submitted");
        (await queries.PayoutAsync(id, KeyedSteps.AdvancePayout, "an-advance-that-found-nothing-to-do", default))!.Status.ShouldBe("Settled");
        (await queries.PayoutAsync(id, default))!.Status.ShouldBe("Settled");
    }

    /// <summary>
    /// An opening is a drive of three events. Its process died after the first one and another request's advance wrote the other two: the
    /// opening's key took part in the drive, so its answer is the deposit as the drive left it, Active, and not the Opened it last wrote
    /// nor whatever the deposit became later. A key that took no part sees the deposit as it stands.
    /// </summary>
    [Fact]
    public async Task An_opening_that_died_after_its_first_event_answers_as_the_advance_that_finished_it_left_the_deposit()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 2_000_00);
        var id = await OpenedDepositAsync(h, customer, cause: Key);
        (await h.Send<AdvanceDepositCommand, Unit>(new(id, "the-advance"))).IsSuccess.ShouldBeTrue();
        var queries = h.Restart().Sp.GetRequiredService<ILedgerQueries>();

        (await queries.DepositAsync(id, KeyedSteps.OpenDeposit, Key, default))!.Status.ShouldBe("Active");
        (await h.Send<RedeemDepositCommand, Unit>(new(id, "the-redemption"))).IsSuccess.ShouldBeTrue();

        (await queries.DepositAsync(id, KeyedSteps.OpenDeposit, Key, default))!.Status.ShouldBe("Active");
        (await queries.DepositAsync(id, KeyedSteps.AdvanceDeposit, "the-advance", default))!.Status.ShouldBe("Active");
        (await queries.DepositAsync(id, KeyedSteps.OpenDeposit, "a-key-that-took-no-part", default))!.Status.ShouldBe("Redeemed");
    }

    private static async Task<(KeyedEffects Effects, Guid Id)> PayoutAsync(params (IDomainEvent Event, string? Cause)[] after)
    {
        var events = new InMemoryEventStore();
        var id = Guid.NewGuid();
        var requested = new PayoutRequested(Guid.CreateVersion7(), T0, id, Guid.NewGuid(), Harness.Tenant, Harness.Ccy, 200_00, "GB29NWBK60161331926819");
        await events.AppendAsync(StreamId.For(LedgerServices.PayoutCategory, id), ExpectedRevision.NoStream,
            [new(requested, new EventMetadata(CausationId: Key)), .. after.Select(e => new NewEvent(e.Event, new EventMetadata(CausationId: e.Cause)))], default);
        return (new KeyedEffects(events, NoKeyJournals.Instance), id);
    }

    private static PayoutSubmitted Submitted() => new(Guid.CreateVersion7(), T0, "tr_1");

    private static PayoutSettled Settled() => new(Guid.CreateVersion7(), T0);

    /// <summary>
    /// A payout request that died after its first event answers with the payout as far as a request took it: the submission, whoever
    /// recorded it, and a settlement only when a request got it from the bank in its own call. What the bank's events did later is not
    /// part of any request's answer.
    /// </summary>
    [Fact]
    public async Task A_payout_request_that_died_after_its_first_event_answers_as_far_as_a_request_took_the_payout()
    {
        var (finishedByAnAdvance, first) = await PayoutAsync((Submitted(), "the-advance"), (Settled(), null));
        var (submittedByTheBankEvent, second) = await PayoutAsync((Submitted(), null), (Settled(), null));
        var (settledInsideTheAdvance, third) = await PayoutAsync((Submitted(), "the-advance"), (Settled(), "the-advance"));

        Payout.FromHistory((await finishedByAnAdvance.HistoryAsync(KeyedSteps.RequestPayout, first, Key, default)).ShouldNotBeNull()).Status.ShouldBe(PayoutStatus.Submitted);
        Payout.FromHistory((await finishedByAnAdvance.HistoryAsync(KeyedSteps.AdvancePayout, first, "the-advance", default)).ShouldNotBeNull()).Status.ShouldBe(PayoutStatus.Submitted);
        Payout.FromHistory((await submittedByTheBankEvent.HistoryAsync(KeyedSteps.RequestPayout, second, Key, default)).ShouldNotBeNull()).Status.ShouldBe(PayoutStatus.Submitted);
        Payout.FromHistory((await settledInsideTheAdvance.HistoryAsync(KeyedSteps.RequestPayout, third, Key, default)).ShouldNotBeNull()).Status.ShouldBe(PayoutStatus.Settled);
        (await finishedByAnAdvance.HistoryAsync(KeyedSteps.RequestPayout, first, "a-key-that-took-no-part", default)).ShouldBeNull();
        (await submittedByTheBankEvent.HistoryAsync(KeyedSteps.AdvancePayout, second, "an-advance-that-found-nothing-to-do", default)).ShouldBeNull();
    }

    /// <summary>
    /// A deposit cancelled before it was funded, by a key whose answer was lost. Its cancellation posted nothing, so the lock refund the next
    /// cancel returns under the outcome reference is no cancellation of that key's own: on Postgres the book records that refund on the key
    /// that happened to post it, and that record must not turn a second cancel into the owner of the first one's event. A cancellation of a
    /// funded deposit refunds the principal under the same reference, and there the refund on the key still proves it.
    /// </summary>
    [Fact]
    public async Task A_lock_refund_another_cancel_posted_never_makes_it_the_owner_of_a_cancellation_that_moved_no_money()
    {
        async Task<KeyedEffects> CancelledAsync(Guid id, bool funded)
        {
            var events = new InMemoryEventStore();
            var history = new List<NewEvent>
            {
                new(new TermDepositOpened(Guid.CreateVersion7(), T0, id, Guid.NewGuid(), Harness.Tenant, Harness.Ccy, 1_000_00, 30, 250, "acme"), new EventMetadata(CausationId: "the-opening")),
            };
            if (funded)
            {
                history.Add(new(new TermDepositFunded(Guid.CreateVersion7(), T0), new EventMetadata(CausationId: "the-opening")));
            }

            history.Add(new(new TermDepositCancelled(Guid.CreateVersion7(), T0, funded), new EventMetadata(CausationId: "the-first-cancel")));
            await events.AppendAsync(StreamId.For(LedgerServices.DepositCategory, id), ExpectedRevision.NoStream, history, default);
            return new KeyedEffects(events, new Posted(Books.DepositOutcomeReference(id)));
        }

        var opened = Guid.NewGuid();
        var funded = Guid.NewGuid();

        (await (await CancelledAsync(opened, funded: false)).AppliedAsync(KeyedSteps.CancelDeposit, opened, "the-second-cancel", default)).ShouldBeFalse();
        (await (await CancelledAsync(opened, funded: false)).AppliedAsync(KeyedSteps.CancelDeposit, opened, "the-second-cancel", default, posted: true)).ShouldBeFalse();
        (await (await CancelledAsync(funded, funded: true)).AppliedAsync(KeyedSteps.CancelDeposit, funded, "the-key-that-refunded", default)).ShouldBeTrue();
    }

    private sealed class Posted(params string[] references) : IKeyJournals
    {
        public Task<bool> PostedAsync(string reference, CancellationToken ct) => Task.FromResult(references.Contains(reference));
    }

    private static readonly DateTimeOffset T0 = new(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);

    /// <summary>A payment whose capture was recorded by somebody else: the event carries another request's key, or none at all.</summary>
    private static async Task<(InMemoryEventStore Events, Guid Id)> CapturedBySomebodyElseAsync(string? cause, bool settled = false)
    {
        var events = new InMemoryEventStore();
        var id = Guid.NewGuid();
        var history = new List<NewEvent>
        {
            new(new CardAuthorized(Guid.CreateVersion7(), T0, id, Guid.NewGuid(), Harness.Tenant, Harness.Ccy, 40_00, "coffee"), new EventMetadata(CausationId: "the-authorization")),
            new(new CardCaptured(Guid.CreateVersion7(), T0, 25_00), new EventMetadata(CausationId: cause)),
        };
        if (settled)
        {
            history.Add(new(new CardSettled(Guid.CreateVersion7(), T0), new EventMetadata(CausationId: "the-settlement")));
        }

        await events.AppendAsync(StreamId.For(LedgerServices.CardCategory, id), ExpectedRevision.NoStream, history, default);
        return (events, id);
    }

    [Fact]
    public async Task An_event_another_request_recorded_is_the_keys_own_only_when_the_key_posted_the_journal_it_stands_for()
    {
        var (events, id) = await CapturedBySomebodyElseAsync(cause: null, settled: true);
        var capture = KeyedSteps.CaptureCard(25_00);

        var withoutTheJournal = await new KeyedEffects(events, NoKeyJournals.Instance).HistoryAsync(capture, id, Key, default);
        var withAnotherJournal = await new KeyedEffects(events, new Posted(Books.CardSettleReference(id))).HistoryAsync(capture, id, Key, default);
        var withTheJournal = await new KeyedEffects(events, new Posted(Books.CardCloseReference(id))).HistoryAsync(capture, id, Key, default);
        var postedInThisAttempt = await new KeyedEffects(events, NoKeyJournals.Instance).HistoryAsync(capture, id, Key, default, posted: true);
        var anotherAmount = await new KeyedEffects(events, new Posted(Books.CardCloseReference(id))).HistoryAsync(KeyedSteps.CaptureCard(30_00), id, Key, default);
        var theOtherClose = await new KeyedEffects(events, new Posted(Books.CardCloseReference(id))).HistoryAsync(KeyedSteps.ReverseCard, id, Key, default);

        withoutTheJournal.ShouldBeNull();
        withAnotherJournal.ShouldBeNull();
        withTheJournal.ShouldNotBeNull().Select(e => e.GetType()).ShouldBe([typeof(CardAuthorized), typeof(CardCaptured)]);
        postedInThisAttempt.ShouldNotBeNull().Count.ShouldBe(2);
        anotherAmount.ShouldBeNull();
        theOtherClose.ShouldBeNull();
    }

    [Fact]
    public async Task An_event_that_carries_another_keys_cause_is_never_taken_for_this_keys_without_the_journal()
    {
        var (events, id) = await CapturedBySomebodyElseAsync(cause: "somebody-else");
        var effects = new KeyedEffects(events, NoKeyJournals.Instance);

        (await effects.AppliedAsync(KeyedSteps.CaptureCard(25_00), id, Key, default)).ShouldBeFalse();
        (await effects.AppliedAsync(KeyedSteps.CaptureCard(25_00), id, "somebody-else", default)).ShouldBeTrue();
        (await effects.OrAppliedAsync(CardErrors.WrongState(CardPaymentStatus.Captured, "capture"), KeyedSteps.CaptureCard(25_00), id, Key, default)).IsFailure.ShouldBeTrue();
        (await effects.OrAppliedAsync(CardErrors.WrongState(CardPaymentStatus.Captured, "capture"), KeyedSteps.CaptureCard(25_00), id, "somebody-else", default)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_release_whose_journal_the_expiry_worker_recorded_as_an_expiry_is_still_that_keys_release()
    {
        var events = new InMemoryEventStore();
        var id = Guid.NewGuid();
        await events.AppendAsync(StreamId.For(LedgerServices.FundHoldCategory, id), ExpectedRevision.NoStream,
        [
            new(new FundHoldPlaced(Guid.CreateVersion7(), T0, id, Guid.NewGuid(), Harness.Tenant, Harness.Ccy, 40_00, "hotel", T0.AddMinutes(10)), new EventMetadata(CausationId: "the-placement")),
            new(new FundHoldExpired(Guid.CreateVersion7(), T0.AddMinutes(11), 40_00, T0.AddMinutes(10)), EventMetadata.Empty),
        ], default);

        var own = await new KeyedEffects(events, new Posted(Books.CloseReference(id))).HistoryAsync(KeyedSteps.ReleaseFundHold, id, Key, default);
        var notOwn = await new KeyedEffects(events, NoKeyJournals.Instance).HistoryAsync(KeyedSteps.ReleaseFundHold, id, Key, default);

        FundHold.FromHistory(own.ShouldNotBeNull()).Status.ShouldBe(FundHoldStatus.Expired);
        notOwn.ShouldBeNull();
    }
}
