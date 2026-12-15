using Lab.EventSourcing;
using Lab.InMemory;
using Lab.SharedKernel;

namespace Lab.BuildingBlocks.Tests;

/// <summary>
/// Plays an event store that stops answering on an append. With <c>commits</c> the events land first and only the answer is lost, which is
/// what a saturated EventStoreDB does when the client deadline runs out; without it the append never happened.
/// </summary>
public sealed class LosesAppendAnswers(InMemoryEventStore inner, int answersToLose, bool commits) : IEventStore
{
    private int _lost;

    public int Appends { get; private set; }

    public Task<IReadOnlyList<StoredEvent>> ReadStreamAsync(StreamId stream, long fromRevision, CancellationToken ct) =>
        inner.ReadStreamAsync(stream, fromRevision, ct);

    public Task<StoredEvent?> ReadLastAsync(StreamId stream, CancellationToken ct) => inner.ReadLastAsync(stream, ct);

    public async Task<long> AppendAsync(StreamId stream, ExpectedRevision expected, IReadOnlyList<NewEvent> events, CancellationToken ct)
    {
        Appends++;
        if (_lost < answersToLose)
        {
            _lost++;
            if (commits)
            {
                await inner.AppendAsync(stream, expected, events, ct);
            }

            throw new AppendOutcomeUnknownException(stream, expected);
        }

        return await inner.AppendAsync(stream, expected, events, ct);
    }
}

/// <summary>
/// Plays the late landing: an armed append is held back and answered as unknown, then lands just before the next append to the same stream,
/// so that next append, decided on the reload that did not see it yet, loses its expected-revision race. <c>conflictsFirst</c> makes that
/// many appends lose to another writer before the held-back one.
/// </summary>
public sealed class LandsLate(InMemoryEventStore inner, int conflictsFirst) : IEventStore
{
    private int _conflicts;
    private bool _held;
    private (StreamId Stream, ExpectedRevision Expected, IReadOnlyList<NewEvent> Events)? _pending;

    public int Appends { get; private set; }

    public Task<IReadOnlyList<StoredEvent>> ReadStreamAsync(StreamId stream, long fromRevision, CancellationToken ct) =>
        inner.ReadStreamAsync(stream, fromRevision, ct);

    public Task<StoredEvent?> ReadLastAsync(StreamId stream, CancellationToken ct) => inner.ReadLastAsync(stream, ct);

    public async Task<long> AppendAsync(StreamId stream, ExpectedRevision expected, IReadOnlyList<NewEvent> events, CancellationToken ct)
    {
        Appends++;
        if (_conflicts < conflictsFirst)
        {
            _conflicts++;
            throw new ConcurrencyException(stream, expected);
        }

        if (!_held)
        {
            _held = true;
            _pending = (stream, expected, events);
            throw new AppendOutcomeUnknownException(stream, expected);
        }

        if (_pending is { } late && late.Stream == stream)
        {
            _pending = null;
            await inner.AppendAsync(late.Stream, late.Expected, late.Events, ct);
        }

        return await inner.AppendAsync(stream, expected, events, ct);
    }
}

/// <summary>A clock that only moves when told to, so a test can make an append take as long as a real client deadline.</summary>
public sealed class ManualClock : TimeProvider
{
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

/// <summary>Commits the first append, lets <c>deadline</c> pass on the clock and then loses the answer, the way DeadlineExceeded arrives.</summary>
public sealed class AnswersAfterTheDeadline(InMemoryEventStore inner, ManualClock clock, TimeSpan deadline) : IEventStore
{
    public int Appends { get; private set; }

    public Task<IReadOnlyList<StoredEvent>> ReadStreamAsync(StreamId stream, long fromRevision, CancellationToken ct) =>
        inner.ReadStreamAsync(stream, fromRevision, ct);

    public Task<StoredEvent?> ReadLastAsync(StreamId stream, CancellationToken ct) => inner.ReadLastAsync(stream, ct);

    public async Task<long> AppendAsync(StreamId stream, ExpectedRevision expected, IReadOnlyList<NewEvent> events, CancellationToken ct)
    {
        Appends++;
        var revision = await inner.AppendAsync(stream, expected, events, ct);
        if (Appends == 1)
        {
            clock.Advance(deadline);
            throw new AppendOutcomeUnknownException(stream, expected);
        }

        return revision;
    }
}

public sealed class SteppingClock(TimeSpan step) : TimeProvider
{
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Add(ref _ticks, step.Ticks);
}

public class AppendOutcomeUnknownTests
{
    private static readonly UnknownOutcomeBudget NoWait = UnknownOutcomeBudget.Default with { MinBackoff = TimeSpan.Zero, MaxBackoff = TimeSpan.Zero };

    private static readonly ConcurrencyRetry Keyed = ConcurrencyRetry.Default.Resolving(NoWait);

    private static async Task<(AggregateExecutor<Counter, Guid> Executor, TStore Store, InMemoryEventStore Memory, Guid Id)> SetUpAsync<TStore>(
        Func<InMemoryEventStore, TStore> wrap) where TStore : IEventStore
    {
        var memory = new InMemoryEventStore();
        var counter = Counter.Create(Guid.NewGuid());
        await new EventSourcedRepository<Counter, Guid>(memory, "counter").SaveAsync(counter, null, CancellationToken.None);
        var store = wrap(memory);
        return (new AggregateExecutor<Counter, Guid>(new EventSourcedRepository<Counter, Guid>(store, "counter")), store, memory, counter.Id);
    }

    private static Result IncrementOnce(Counter c) => c.Total >= 1 ? Result.Success() : c.Increment(1);

    private static Task<(AggregateExecutor<Counter, Guid> Executor, LosesAppendAnswers Store, InMemoryEventStore Memory, Guid Id)> SetUpAsync(
        int answersToLose, bool commits) =>
        SetUpAsync(memory => new LosesAppendAnswers(memory, answersToLose, commits));

    private static async Task<int> IncrementsOf(InMemoryEventStore memory, Guid id) =>
        (await memory.ReadStreamAsync(StreamId.For("counter", id), 0, CancellationToken.None)).Count(e => e.Data is Incremented);

    [Fact]
    public async Task With_the_keyed_policy_an_append_committed_but_unanswered_is_found_on_reload_and_saved_once()
    {
        var (executor, store, memory, id) = await SetUpAsync(answersToLose: 1, commits: true);
        var raisedPerDecision = new List<int>();

        var result = await executor.ExecuteAsync(id, c =>
        {
            var outcome = c.Total >= 1 ? Result.Success() : c.Increment(1);
            raisedPerDecision.Add(c.UncommittedEvents.Count);
            return outcome;
        }, null, CancellationToken.None, retry: Keyed);

        result.IsSuccess.ShouldBeTrue();
        raisedPerDecision.ShouldBe([1, 0]);
        store.Appends.ShouldBe(1);
        (await IncrementsOf(memory, id)).ShouldBe(1);
    }

    [Fact]
    public async Task With_the_default_policy_an_unknown_outcome_reaches_the_caller_unchanged()
    {
        var (executor, store, memory, id) = await SetUpAsync(answersToLose: 1, commits: true);
        var decisions = 0;

        var thrown = await Should.ThrowAsync<AppendOutcomeUnknownException>(() => executor.ExecuteAsync(id, c =>
        {
            decisions++;
            return c.Total >= 1 ? Result.Success() : c.Increment(1);
        }, null, CancellationToken.None));

        thrown.ShouldBeAssignableTo<StoreOutcomeUnknownException>();
        thrown.Expected.Kind.ShouldBe(ExpectedRevisionKind.At);
        decisions.ShouldBe(1);
        store.Appends.ShouldBe(1);
        (await IncrementsOf(memory, id)).ShouldBe(1);
    }

    [Fact]
    public async Task With_the_keyed_policy_an_append_that_never_landed_is_decided_and_saved_again()
    {
        var (executor, store, memory, id) = await SetUpAsync(answersToLose: 1, commits: false);

        var result = await executor.ExecuteAsync(id, c => c.Total >= 1 ? Result.Success() : c.Increment(1), null, CancellationToken.None,
            retry: Keyed);

        result.IsSuccess.ShouldBeTrue();
        store.Appends.ShouldBe(2);
        (await IncrementsOf(memory, id)).ShouldBe(1);
    }

    [Fact]
    public async Task With_the_keyed_policy_an_outcome_still_unknown_after_the_last_attempt_reaches_the_caller()
    {
        var (executor, store, memory, id) = await SetUpAsync(answersToLose: int.MaxValue, commits: false);

        await Should.ThrowAsync<AppendOutcomeUnknownException>(() => executor.ExecuteAsync(
            id, c => c.Total >= 1 ? Result.Success() : c.Increment(1), null, CancellationToken.None, retry: Keyed));

        store.Appends.ShouldBe(Keyed.UnknownOutcome!.MaxRedecides + 1);
        (await IncrementsOf(memory, id)).ShouldBe(0);
    }

    [Fact]
    public void Only_the_keyed_policy_resolves_an_unknown_outcome()
    {
        ConcurrencyRetry.Default.ResolvesUnknownOutcome.ShouldBeFalse();
        new ConcurrencyRetry(30, TimeSpan.FromMilliseconds(50)).ResolvesUnknownOutcome.ShouldBeFalse();
        ConcurrencyRetry.Keyed.ResolvesUnknownOutcome.ShouldBeTrue();
        ConcurrencyRetry.Keyed.MaxAttempts.ShouldBe(ConcurrencyRetry.Default.MaxAttempts);
    }

    [Fact]
    public async Task A_late_landing_that_uses_up_the_conflict_attempts_surfaces_the_unknown_outcome_never_a_conflict()
    {
        var (executor, store, memory, id) = await SetUpAsync(memory => new LandsLate(memory, conflictsFirst: 0));
        var policy = new ConcurrencyRetry(1, TimeSpan.Zero).Resolving(NoWait);

        var thrown = await Should.ThrowAsync<AppendOutcomeUnknownException>(() =>
            executor.ExecuteAsync(id, IncrementOnce, null, CancellationToken.None, retry: policy));

        thrown.ShouldBeAssignableTo<StoreOutcomeUnknownException>();
        store.Appends.ShouldBe(2);
        (await IncrementsOf(memory, id)).ShouldBe(1);

        var repeat = await executor.ExecuteAsync(id, IncrementOnce, null, CancellationToken.None, retry: policy);

        repeat.IsSuccess.ShouldBeTrue();
        store.Appends.ShouldBe(2);
        (await IncrementsOf(memory, id)).ShouldBe(1);
    }

    [Fact]
    public async Task A_late_landing_with_conflict_attempts_left_is_found_on_the_next_reload_and_succeeds_once()
    {
        var (executor, store, memory, id) = await SetUpAsync(memory => new LandsLate(memory, conflictsFirst: 0));
        var raisedPerDecision = new List<int>();

        var result = await executor.ExecuteAsync(id, c =>
        {
            var outcome = IncrementOnce(c);
            raisedPerDecision.Add(c.UncommittedEvents.Count);
            return outcome;
        }, null, CancellationToken.None, retry: new ConcurrencyRetry(2, TimeSpan.Zero).Resolving(NoWait));

        result.IsSuccess.ShouldBeTrue();
        raisedPerDecision.ShouldBe([1, 1, 0]);
        store.Appends.ShouldBe(2);
        (await IncrementsOf(memory, id)).ShouldBe(1);
    }

    [Fact]
    public async Task A_conflict_before_the_lost_answer_does_not_turn_the_late_landing_into_a_conflict()
    {
        var (executor, _, memory, id) = await SetUpAsync(memory => new LandsLate(memory, conflictsFirst: 1));

        var thrown = await Should.ThrowAsync<AppendOutcomeUnknownException>(() => executor.ExecuteAsync(
            id, IncrementOnce, null, CancellationToken.None, retry: new ConcurrencyRetry(2, TimeSpan.Zero).Resolving(NoWait)));

        thrown.Expected.Kind.ShouldBe(ExpectedRevisionKind.At);
        (await IncrementsOf(memory, id)).ShouldBe(1);
        (await executor.ExecuteAsync(id, IncrementOnce, null, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        (await IncrementsOf(memory, id)).ShouldBe(1);
    }

    [Fact]
    public async Task Unknown_outcomes_spend_their_own_budget_and_leave_the_conflict_attempts_to_conflicts()
    {
        var (executor, store, memory, id) = await SetUpAsync(answersToLose: 2, commits: false);

        var result = await executor.ExecuteAsync(
            id, IncrementOnce, null, CancellationToken.None, retry: new ConcurrencyRetry(1, TimeSpan.Zero).Resolving(NoWait));

        result.IsSuccess.ShouldBeTrue();
        store.Appends.ShouldBe(3);
        (await IncrementsOf(memory, id)).ShouldBe(1);
    }

    [Fact]
    public async Task The_unknown_outcome_budget_stops_redeciding_after_its_maximum_and_surfaces_the_unknown()
    {
        var (executor, store, memory, id) = await SetUpAsync(answersToLose: int.MaxValue, commits: false);
        var budget = NoWait with { MaxRedecides = 1 };

        await Should.ThrowAsync<AppendOutcomeUnknownException>(() => executor.ExecuteAsync(
            id, IncrementOnce, null, CancellationToken.None, retry: new ConcurrencyRetry(30, TimeSpan.Zero).Resolving(budget)));

        store.Appends.ShouldBe(2);
        (await IncrementsOf(memory, id)).ShouldBe(0);
    }

    [Fact]
    public async Task No_redecide_starts_once_the_elapsed_cap_has_passed()
    {
        var (executor, store, _, id) = await SetUpAsync(answersToLose: int.MaxValue, commits: false);
        var budget = NoWait with { MaxRedecides = 10, ElapsedCap = TimeSpan.FromSeconds(3), Clock = new SteppingClock(TimeSpan.FromSeconds(2)) };

        await Should.ThrowAsync<AppendOutcomeUnknownException>(() => executor.ExecuteAsync(
            id, IncrementOnce, null, CancellationToken.None, retry: ConcurrencyRetry.Default.Resolving(budget)));

        store.Appends.ShouldBe(2);
    }

    [Fact]
    public async Task An_unknown_outcome_that_arrives_after_a_full_client_deadline_is_still_redecided_once_and_succeeds()
    {
        var clock = new ManualClock();
        var (executor, store, memory, id) = await SetUpAsync(memory => new AnswersAfterTheDeadline(memory, clock, TimeSpan.FromSeconds(10)));
        var budget = NoWait with { Clock = clock };

        var result = await executor.ExecuteAsync(id, IncrementOnce, null, CancellationToken.None, retry: ConcurrencyRetry.Default.Resolving(budget));

        result.IsSuccess.ShouldBeTrue();
        store.Appends.ShouldBe(1);
        (await IncrementsOf(memory, id)).ShouldBe(1);
    }

    [Fact]
    public async Task A_reload_the_store_cannot_answer_after_a_lost_answer_surfaces_the_unknown_write_not_the_read()
    {
        var (executor, _, memory, id) = await SetUpAsync(memory => new SilentAfterLostAnswer(memory));

        var thrown = await Should.ThrowAsync<StoreOutcomeUnknownException>(() =>
            executor.ExecuteAsync(id, IncrementOnce, null, CancellationToken.None, retry: Keyed));

        thrown.ShouldBeOfType<AppendOutcomeUnknownException>();
        (await IncrementsOf(memory, id)).ShouldBe(1);
    }

    [Fact]
    public void The_unknown_outcome_backoff_is_always_on_and_stays_inside_its_bounds()
    {
        var budget = UnknownOutcomeBudget.Default;

        budget.MaxRedecides.ShouldBe(2);
        budget.ElapsedCap.ShouldBeLessThan(TimeSpan.FromSeconds(30));
        budget.DelayAt(0).ShouldBe(TimeSpan.FromMilliseconds(100));
        budget.DelayAt(0.5).ShouldBe(TimeSpan.FromMilliseconds(550));
        budget.DelayAt(1).ShouldBe(TimeSpan.FromMilliseconds(1000));
        budget.DelayAt(7).ShouldBe(TimeSpan.FromMilliseconds(1000));
        var delays = Enumerable.Range(0, 200).Select(_ => budget.NextDelay()).ToList();
        delays.Min().ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(100));
        delays.Max().ShouldBeLessThanOrEqualTo(TimeSpan.FromMilliseconds(1000));
        ConcurrencyRetry.Keyed.MaxBackoff.ShouldBe(TimeSpan.Zero);
        ConcurrencyRetry.Keyed.UnknownOutcome.ShouldBe(budget);
    }
}

/// <summary>The first append lands and its answer is lost; from then on every read of that stream fails as if the store had gone silent.</summary>
public sealed class SilentAfterLostAnswer(InMemoryEventStore inner) : IEventStore
{
    private StreamId? _silent;

    public Task<IReadOnlyList<StoredEvent>> ReadStreamAsync(StreamId stream, long fromRevision, CancellationToken ct) =>
        stream == _silent ? throw new StoreUnavailableException($"Reading stream '{stream}' timed out.") : inner.ReadStreamAsync(stream, fromRevision, ct);

    public Task<StoredEvent?> ReadLastAsync(StreamId stream, CancellationToken ct) => inner.ReadLastAsync(stream, ct);

    public async Task<long> AppendAsync(StreamId stream, ExpectedRevision expected, IReadOnlyList<NewEvent> events, CancellationToken ct)
    {
        await inner.AppendAsync(stream, expected, events, ct);
        _silent = stream;
        throw new AppendOutcomeUnknownException(stream, expected);
    }
}
