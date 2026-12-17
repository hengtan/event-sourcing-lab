using Lab.EventSourcing;
using Lab.InMemory;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;
using LedgerServices = Lab.Ledger.Application.ServiceCollectionExtensions;

namespace Lab.Ledger.Tests;

/// <summary>
/// The two ways out of Opened and the two ways out of Funded, raced while one of them is stopped between its journal and its event. The
/// book decides each race: activation and cancellation share one outcome reference, and a lock that reaches the book behind a cancellation
/// is returned. Whatever the order, the money moves the way the stream ends up telling it, and the deposit can still be redeemed when it
/// says Active.
/// </summary>
public class DepositOutcomeTests
{
    private const long Funding = 2_000_00;
    private const long Principal = 1_000_00;
    private const long Reward = 25_00;

    /// <summary>Stops the command that reaches <paramref name="at"/> for the <paramref name="skip"/>+1th time: for good, or until the test opens it.</summary>
    private sealed class Stop(LedgerFaultPoint at, bool crash, int skip = 0) : IFaultPoint
    {
        private int _visits;

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Open { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask ReachAsync(LedgerFaultPoint point, Guid aggregateId, CancellationToken ct)
        {
            if (point != at || Interlocked.Increment(ref _visits) != skip + 1)
            {
                return;
            }

            Reached.TrySetResult();
            if (crash)
            {
                throw new InvalidOperationException($"the process died at {point}");
            }

            await Open.Task;
        }
    }

    private static IAggregateRepository<TermDeposit, Guid> Deposits(Harness h) => h.Sp.GetRequiredService<IAggregateRepository<TermDeposit, Guid>>();

    private static async Task<TermDeposit> DepositAsync(Harness h, Guid id) => (await Deposits(h).LoadAsync(id, default))!;

    private static Task<long> DepositAccount(Harness h, Guid customer) =>
        h.Journals.BalanceAsync(AccountCode.TermDeposit(Harness.Tenant, customer, Harness.Ccy), default);

    private static Task<long> RewardAccount(Harness h) =>
        h.Journals.BalanceAsync(AccountCode.RewardFunding(Harness.Tenant, "acme", Harness.Ccy), default);

    /// <summary>A deposit an opening left in Opened, with nothing in the book: the opening died after its first event.</summary>
    private static async Task<Guid> OpenedAsync(Harness h, Guid customer)
    {
        await h.Fund(customer, Funding);
        var deposit = TermDeposit.Open(Guid.NewGuid(), customer, Harness.Tenant, Harness.Ccy, Principal, 30, 250, "acme", h.Time.GetUtcNow()).Value;
        await Deposits(h).SaveAsync(deposit, EventMetadata.Empty, default);
        return deposit.Id;
    }

    /// <summary>A deposit an opening left in Funded, with its principal locked: the opening died after its second event.</summary>
    private static async Task<Guid> FundedAsync(Harness h, Guid customer)
    {
        var id = await OpenedAsync(h, customer);
        var deposit = await DepositAsync(h, id);
        deposit.MarkFunded(h.Time.GetUtcNow()).IsSuccess.ShouldBeTrue();
        (await h.Journals.PostAsync(Books.LockPrincipal(deposit, h.Time.GetUtcNow()).Value, default)).IsSuccess.ShouldBeTrue();
        await Deposits(h).SaveAsync(deposit, EventMetadata.Empty, default);
        return id;
    }

    [Fact]
    public async Task A_cancellation_that_died_after_its_refund_wins_over_an_advance_that_comes_after_it()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        var id = await FundedAsync(h, customer);

        await Should.ThrowAsync<InvalidOperationException>(() =>
            h.Restart(new Stop(LedgerFaultPoint.AfterJournalPost, crash: true)).Send<CancelDepositCommand, Unit>(new(id, "the-cancellation")));
        var advanced = await h.Restart().Send<AdvanceDepositCommand, Unit>(new(id, "the-advance"));
        var redeemed = await h.Restart().Send<RedeemDepositCommand, Unit>(new(id, "the-redemption"));

        advanced.IsSuccess.ShouldBeTrue(advanced.IsFailure ? advanced.Error.Code : null);
        (await DepositAsync(h, id)).Status.ShouldBe(TermDepositStatus.Cancelled);
        redeemed.Error.Code.ShouldBe("deposit.wrong_state");
        (await h.Wallet(customer)).ShouldBe(Funding);
        (await DepositAccount(h, customer)).ShouldBe(0);
        (await RewardAccount(h)).ShouldBe(0);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task An_advance_that_died_after_paying_the_reward_wins_over_a_cancellation_that_comes_after_it()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        var id = await FundedAsync(h, customer);

        await Should.ThrowAsync<InvalidOperationException>(() =>
            h.Restart(new Stop(LedgerFaultPoint.AfterJournalPost, crash: true)).Send<AdvanceDepositCommand, Unit>(new(id, "the-advance")));
        var cancelled = await h.Restart().Send<CancelDepositCommand, Unit>(new(id, "the-cancellation"));
        var retried = await h.Restart().Send<AdvanceDepositCommand, Unit>(new(id, "the-advance"));

        cancelled.Error.Code.ShouldBe("deposit.wrong_state");
        retried.IsSuccess.ShouldBeTrue(retried.IsFailure ? retried.Error.Code : null);
        (await DepositAsync(h, id)).Status.ShouldBe(TermDepositStatus.Active);
        (await h.Wallet(customer)).ShouldBe(Funding - Principal + Reward);
        (await DepositAccount(h, customer)).ShouldBe(Principal);
        (await RewardAccount(h)).ShouldBe(-Reward);

        (await h.Restart().Send<RedeemDepositCommand, Unit>(new(id, "the-redemption"))).IsSuccess.ShouldBeTrue();
        (await h.Wallet(customer)).ShouldBe(Funding);
        (await h.Balanced()).ShouldBeTrue();
    }

    /// <summary>
    /// The two outcomes paused between the book and the stream at the same time. The book took the cancellation's refund first, so the
    /// advance's reward is refused, and the advance records the cancellation the book holds instead of activating.
    /// </summary>
    [Fact]
    public async Task Of_an_advance_and_a_cancellation_both_stopped_before_their_events_the_one_the_book_took_first_is_the_outcome()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        var id = await FundedAsync(h, customer);
        var cancelStop = new Stop(LedgerFaultPoint.BeforeEventAppend, crash: false);

        var cancelling = h.Restart(cancelStop).Send<CancelDepositCommand, Unit>(new(id, "the-cancellation"));
        await cancelStop.Reached.Task;
        var advanced = await h.Restart().Send<AdvanceDepositCommand, Unit>(new(id, "the-advance"));
        cancelStop.Open.SetResult();
        var cancelled = await cancelling;

        advanced.IsSuccess.ShouldBeTrue(advanced.IsFailure ? advanced.Error.Code : null);
        cancelled.IsSuccess.ShouldBeTrue(cancelled.IsFailure ? cancelled.Error.Code : null);
        (await DepositAsync(h, id)).Status.ShouldBe(TermDepositStatus.Cancelled);
        (await h.Wallet(customer)).ShouldBe(Funding);
        (await RewardAccount(h)).ShouldBe(0);
        (await h.Balanced()).ShouldBeTrue();
    }

    /// <summary>
    /// A book in which the rival outcome lands a moment before this request posts its own: after this request looked for an outcome in the
    /// book and found none, so only the book's refusal can tell it that it lost.
    /// </summary>
    private sealed class RivalPostsFirst(IJournalStore inner, Guid deposit, Func<Journal> rival) : IJournalStore
    {
        private int _fired;

        public async Task<Result<PostOutcome>> PostAsync(Journal journal, CancellationToken ct)
        {
            if (journal.Reference == Books.DepositOutcomeReference(deposit) && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                (await inner.PostAsync(rival(), ct)).IsSuccess.ShouldBeTrue();
            }

            return await inner.PostAsync(journal, ct);
        }

        public Task<long> BalanceAsync(string account, CancellationToken ct) => inner.BalanceAsync(account, ct);

        public Task<IReadOnlyList<Journal>> JournalsAsync(string account, CancellationToken ct) => inner.JournalsAsync(account, ct);

        public Task<IReadOnlyDictionary<string, long>> BalancesAsync(string tenantId, CancellationToken ct) => inner.BalancesAsync(tenantId, ct);

        public Task<Journal?> ByReferenceAsync(string tenantId, string reference, CancellationToken ct) => inner.ByReferenceAsync(tenantId, reference, ct);
    }

    public static TheoryData<string, TermDepositStatus, string?> OutcomesTheBookRefuses() => new()
    {
        { "advance", TermDepositStatus.Cancelled, null },
        { "cancel", TermDepositStatus.Active, "deposit.wrong_state" },
    };

    /// <summary>
    /// The rival's outcome reaches the book between this request's look at the book and its own post. The book refuses this request's
    /// lines, and the request records the rival's outcome from the book before it answers: an advance that lost ends at Cancelled with
    /// success, a cancellation that lost is refused as any cancellation of an active deposit is.
    /// </summary>
    [Theory]
    [MemberData(nameof(OutcomesTheBookRefuses))]
    public async Task An_outcome_the_book_refuses_records_the_rivals_outcome_from_the_book(string command, TermDepositStatus status, string? refusal)
    {
        var setup = new Harness();
        var customer = Guid.NewGuid();
        var id = await FundedAsync(setup, customer);
        var deposit = await DepositAsync(setup, id);
        Journal Rival() => command == "advance"
            ? Books.RefundPrincipal(deposit, setup.Time.GetUtcNow()).Value
            : Books.PayReward(deposit, setup.Time.GetUtcNow()).Value!;
        var h = new Harness(new RivalPostsFirst(setup.Journals, id, Rival), events: setup.Sp.GetRequiredService<InMemoryEventStore>(), time: setup.Time);

        var answer = command == "advance"
            ? await h.Send<AdvanceDepositCommand, Unit>(new(id, "the-request"))
            : await h.Send<CancelDepositCommand, Unit>(new(id, "the-request"));

        (answer.IsFailure ? answer.Error.Code : null).ShouldBe(refusal);
        (await DepositAsync(h, id)).Status.ShouldBe(status);
        (await h.Wallet(customer)).ShouldBe(status == TermDepositStatus.Active ? Funding - Principal + Reward : Funding);
        (await RewardAccount(h)).ShouldBe(status == TermDepositStatus.Active ? -Reward : 0);
        (await h.Balanced()).ShouldBeTrue();
    }

    /// <summary>
    /// An opening posts the lock and pauses before its event. A cancellation of the still Opened deposit records Cancelled and finds the
    /// lock in the book, so it returns it. The opening then finds its deposit cancelled and answers as any retry of it will: cancelled.
    /// </summary>
    [Fact]
    public async Task An_opening_cancelled_between_its_lock_and_its_event_answers_cancelled_and_gets_its_principal_back()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, Funding);
        var open = new OpenDepositCommand(Harness.Tenant, customer, Harness.Ccy, Principal, 30, 250, "acme", "the-opening");
        var id = DerivedId.For("term-deposit", Harness.Tenant, open.IdempotencyKey);
        var stop = new Stop(LedgerFaultPoint.AfterJournalPost, crash: false);

        var opening = h.Restart(stop).Send<OpenDepositCommand, Guid>(open);
        await stop.Reached.Task;
        var cancelled = await h.Restart().Send<CancelDepositCommand, Unit>(new(id, "the-cancellation"));
        stop.Open.SetResult();
        var opened = await opening;
        var retried = await h.Restart().Send<OpenDepositCommand, Guid>(open);

        cancelled.IsSuccess.ShouldBeTrue(cancelled.IsFailure ? cancelled.Error.Code : null);
        opened.Error.Code.ShouldBe("deposit.cancelled");
        retried.Error.Code.ShouldBe("deposit.cancelled");
        (await DepositAsync(h, id)).Status.ShouldBe(TermDepositStatus.Cancelled);
        (await h.Wallet(customer)).ShouldBe(Funding);
        (await DepositAccount(h, customer)).ShouldBe(0);
        (await h.Balanced()).ShouldBeTrue();
    }

    /// <summary>
    /// The other order: the cancellation decides while the deposit is Opened and nothing is in the book, then an advance posts the lock
    /// before the cancellation appends. Nobody stops the lock in the book, so whoever finds the deposit cancelled with it returns it.
    /// </summary>
    [Fact]
    public async Task A_lock_that_reaches_the_book_after_a_cancellation_decided_is_returned()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        var id = await OpenedAsync(h, customer);
        var cancelStop = new Stop(LedgerFaultPoint.BeforeEventAppend, crash: false);
        var advanceStop = new Stop(LedgerFaultPoint.AfterJournalPost, crash: false);

        var cancelling = h.Restart(cancelStop).Send<CancelDepositCommand, Unit>(new(id, "the-cancellation"));
        await cancelStop.Reached.Task;
        var advancing = h.Restart(advanceStop).Send<AdvanceDepositCommand, Unit>(new(id, "the-advance"));
        await advanceStop.Reached.Task;
        cancelStop.Open.SetResult();
        var cancelled = await cancelling;
        advanceStop.Open.SetResult();
        var advanced = await advancing;

        cancelled.IsSuccess.ShouldBeTrue(cancelled.IsFailure ? cancelled.Error.Code : null);
        advanced.IsSuccess.ShouldBeTrue(advanced.IsFailure ? advanced.Error.Code : null);
        (await DepositAsync(h, id)).Status.ShouldBe(TermDepositStatus.Cancelled);
        (await h.Wallet(customer)).ShouldBe(Funding);
        (await DepositAccount(h, customer)).ShouldBe(0);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_lock_whose_advance_died_after_a_cancellation_decided_is_returned_by_the_advances_retry()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        var id = await OpenedAsync(h, customer);
        var cancelStop = new Stop(LedgerFaultPoint.BeforeEventAppend, crash: false);

        var cancelling = h.Restart(cancelStop).Send<CancelDepositCommand, Unit>(new(id, "the-cancellation"));
        await cancelStop.Reached.Task;
        await Should.ThrowAsync<InvalidOperationException>(() =>
            h.Restart(new Stop(LedgerFaultPoint.AfterJournalPost, crash: true)).Send<AdvanceDepositCommand, Unit>(new(id, "the-advance")));
        cancelStop.Open.SetResult();
        (await cancelling).IsSuccess.ShouldBeTrue();
        var locked = await DepositAccount(h, customer);

        var retried = await h.Restart().Send<AdvanceDepositCommand, Unit>(new(id, "the-advance"));

        locked.ShouldBe(0);
        retried.IsSuccess.ShouldBeTrue(retried.IsFailure ? retried.Error.Code : null);
        (await DepositAsync(h, id)).Status.ShouldBe(TermDepositStatus.Cancelled);
        (await h.Wallet(customer)).ShouldBe(Funding);
        (await DepositAccount(h, customer)).ShouldBe(0);
        (await h.Balanced()).ShouldBeTrue();
    }

    /// <summary>A deposit with no reward has nothing to book on activation, so it is funded and activated in one append and is never left in Funded.</summary>
    [Fact]
    public async Task A_deposit_with_no_reward_is_active_as_soon_as_its_principal_is_locked()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, Funding);
        var open = new OpenDepositCommand(Harness.Tenant, customer, Harness.Ccy, Principal, 30, 0, "acme", "the-opening");
        var id = DerivedId.For("term-deposit", Harness.Tenant, open.IdempotencyKey);

        await Should.ThrowAsync<InvalidOperationException>(() =>
            h.Restart(new Stop(LedgerFaultPoint.AfterEventAppend, crash: true, skip: 1)).Send<OpenDepositCommand, Guid>(open));

        (await DepositAsync(h, id)).Status.ShouldBe(TermDepositStatus.Active);
        (await h.Restart().Send<CancelDepositCommand, Unit>(new(id, "the-cancellation"))).Error.Code.ShouldBe("deposit.wrong_state");
        (await DepositAccount(h, customer)).ShouldBe(Principal);
    }

    public static TheoryData<string, string, TermDepositStatus> LegacyOutcomes() => new()
    {
        { "reward", "cancel", TermDepositStatus.Active },
        { "reward", "advance", TermDepositStatus.Active },
        { "refund", "cancel", TermDepositStatus.Cancelled },
        { "refund", "advance", TermDepositStatus.Cancelled },
    };

    /// <summary>
    /// An outcome booked under the reference the reward or the refund used before they shared one, by a request that died before its
    /// event, still decides the deposit: it is recorded from the book and never booked a second time under the new reference.
    /// </summary>
    [Theory]
    [MemberData(nameof(LegacyOutcomes))]
    public async Task An_outcome_booked_under_its_old_reference_is_recorded_from_the_book_and_never_booked_twice(string legacy, string command, TermDepositStatus status)
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        var id = await FundedAsync(h, customer);
        var deposit = await DepositAsync(h, id);
        var lines = legacy == "reward" ? Books.PayReward(deposit, h.Time.GetUtcNow()).Value! : Books.RefundPrincipal(deposit, h.Time.GetUtcNow()).Value;
        var old = Journal.Create($"deposit:{id}:{legacy}", lines.TenantId, lines.Currency, lines.Memo, lines.At, lines.Postings).Value;
        (await h.Journals.PostAsync(old, default)).IsSuccess.ShouldBeTrue();
        var wallet = await h.Wallet(customer);

        _ = command == "cancel"
            ? await h.Restart().Send<CancelDepositCommand, Unit>(new(id, "the-request"))
            : await h.Restart().Send<AdvanceDepositCommand, Unit>(new(id, "the-request"));

        (await DepositAsync(h, id)).Status.ShouldBe(status);
        (await h.Journals.ByReferenceAsync(Harness.Tenant, Books.DepositOutcomeReference(id), default)).ShouldBeNull();
        (await h.Wallet(customer)).ShouldBe(wallet);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task Activation_and_cancellation_book_under_one_reference()
    {
        var h = new Harness();
        var deposit = await DepositAsync(h, await FundedAsync(h, Guid.NewGuid()));

        Books.PayReward(deposit, h.Time.GetUtcNow()).Value!.Reference.ShouldBe(Books.RefundPrincipal(deposit, h.Time.GetUtcNow()).Value.Reference);
        (await h.Sp.GetRequiredService<IEventStore>().ReadStreamAsync(StreamId.For(LedgerServices.DepositCategory, deposit.Id), 0, default)).Count.ShouldBe(2);
    }
}
