using System.Data.Common;
using System.Diagnostics;
using Lab.Ledger.Application;
using Lab.Ledger.Infrastructure;

namespace Lab.Ledger.Tests;

public sealed class ReplicaReadsTests
{
    private static readonly ReplicaReadOptions Short = new(TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(5));

    private static WalPosition At(string text) => WalPosition.TryParse(text, out var position) ? position : throw new ArgumentException(text);

    [Theory]
    [InlineData("0/0", 0UL)]
    [InlineData("0/16B3748", 0x16B3748UL)]
    [InlineData("16/B374D848", 0x16B374D848UL)]
    [InlineData("FFFFFFFF/FFFFFFFF", ulong.MaxValue)]
    public void A_position_reads_and_prints_the_way_postgres_does(string text, ulong value)
    {
        WalPosition.TryParse(text, out var position).ShouldBeTrue();

        position.Value.ShouldBe(value);
        position.ToString().ShouldBe(text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("16B3748")]
    [InlineData("/1")]
    [InlineData("1/")]
    [InlineData("G/1")]
    [InlineData("-1/1")]
    [InlineData("1/2/3")]
    [InlineData("100000000/0")]
    [InlineData(" 0/1")]
    public void Anything_else_is_not_a_position(string? text) =>
        WalPosition.TryParse(text, out _).ShouldBeFalse();

    [Fact]
    public void Positions_order_by_the_high_word_first() =>
        (At("1/0") > At("0/FFFFFFFF")).ShouldBeTrue();

    [Fact]
    public async Task A_read_without_a_token_goes_to_the_replica_without_asking_it_anything()
    {
        var positions = new ScriptedPositions();
        var route = await new ReadYourWritesRouter(positions, Short, TimeProvider.System).RouteAsync(null, default);

        route.ShouldBe(new ReadRoute(ReadSource.Replica, ReadReasons.Unpinned, TimeSpan.Zero));
        positions.Asked.ShouldBe(0);
    }

    [Fact]
    public async Task A_replica_already_past_the_token_serves_the_read()
    {
        var positions = new ScriptedPositions { Replayed = At("0/200") };
        var route = await new ReadYourWritesRouter(positions, Short, TimeProvider.System).RouteAsync(At("0/200"), default);

        route.Source.ShouldBe(ReadSource.Replica);
        route.Reason.ShouldBe(ReadReasons.CaughtUp);
        positions.Asked.ShouldBe(1);
    }

    [Fact]
    public async Task The_read_waits_while_the_replica_catches_up()
    {
        var positions = new ScriptedPositions { Replayed = At("0/100"), CatchUpAfter = 3, CatchUpTo = At("0/300") };
        var clock = new SteppedClock();
        var route = await clock.RunAsync(() => new ReadYourWritesRouter(positions, new(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(5)), clock)
            .RouteAsync(At("0/300"), default));

        route.Source.ShouldBe(ReadSource.Replica);
        route.Reason.ShouldBe(ReadReasons.CaughtUp);
        positions.Asked.ShouldBe(4);
        route.Waited.ShouldBe(TimeSpan.FromMilliseconds(15));
    }

    [Fact]
    public async Task A_replica_that_stays_behind_sends_the_read_to_the_primary_after_the_bound()
    {
        var positions = new ScriptedPositions { Replayed = At("0/100") };
        var clock = new SteppedClock();
        var route = await clock.RunAsync(() => new ReadYourWritesRouter(positions, Short, clock).RouteAsync(At("0/200"), default));

        route.Source.ShouldBe(ReadSource.Primary);
        route.Reason.ShouldBe(ReadReasons.ReplicaBehind);
        route.Waited.ShouldBe(Short.MaxWait);
        positions.Asked.ShouldBe(31);
    }

    [Fact]
    public async Task A_replica_that_does_not_answer_sends_the_read_to_the_primary_at_once()
    {
        var positions = new ScriptedPositions { Fail = true };
        var route = await new ReadYourWritesRouter(positions, Short, TimeProvider.System).RouteAsync(At("0/200"), default);

        route.Source.ShouldBe(ReadSource.Primary);
        route.Reason.ShouldBe(ReadReasons.ReplicaUnavailable);
        positions.Asked.ShouldBe(1);
    }

    [Fact]
    public async Task A_replica_that_answered_behind_and_runs_out_the_wait_on_a_later_check_is_behind_not_unavailable()
    {
        var positions = new ScriptedPositions { Replayed = At("0/100"), HangAfter = 2 };
        var clock = new SteppedClock();
        var route = await clock.RunAsync(() => new ReadYourWritesRouter(positions, Short, clock).RouteAsync(At("0/200"), default));

        route.Source.ShouldBe(ReadSource.Primary);
        route.Reason.ShouldBe(ReadReasons.ReplicaBehind);
        route.Waited.ShouldBe(Short.MaxWait);
        positions.Asked.ShouldBe(3);
    }

    [Fact]
    public async Task A_replica_that_hangs_instead_of_refusing_still_costs_at_most_the_wait()
    {
        var positions = new ScriptedPositions { Hang = true };
        var clock = new SteppedClock();
        var route = await clock.RunAsync(() => new ReadYourWritesRouter(positions, Short, clock).RouteAsync(At("0/200"), default));

        route.Source.ShouldBe(ReadSource.Primary);
        route.Reason.ShouldBe(ReadReasons.ReplicaUnavailable);
        route.Waited.ShouldBe(Short.MaxWait);
        positions.Asked.ShouldBe(1);
    }

    [Fact]
    public async Task A_copy_that_is_not_replaying_is_never_trusted_with_a_token()
    {
        var positions = new ScriptedPositions { Replayed = null };
        var route = await new ReadYourWritesRouter(positions, Short, TimeProvider.System).RouteAsync(At("0/1"), default);

        route.Source.ShouldBe(ReadSource.Primary);
        route.Reason.ShouldBe(ReadReasons.NotReplaying);
    }

    [Fact]
    public async Task A_replica_that_fails_during_the_read_is_replaced_by_the_primary()
    {
        var primary = new InMemoryJournalStore();
        var replica = new BrokenStore();
        var reads = new ReplicaRoutedReads(primary, replica, new ReadYourWritesRouter(new ScriptedPositions(), Short, TimeProvider.System));

        var routed = await reads.ReadAsync(null, (store, ct) => store.BalanceAsync("uk:wallet:x:GBP", ct), default);

        routed.Value.ShouldBe(0);
        routed.Route.Source.ShouldBe(ReadSource.Primary);
        routed.Route.Reason.ShouldBe(ReadReasons.ReplicaUnavailable);
    }

    [Fact]
    public async Task A_bug_in_the_read_is_not_mistaken_for_an_outage()
    {
        var reads = new ReplicaRoutedReads(new InMemoryJournalStore(), new InMemoryJournalStore(), new ReadYourWritesRouter(new ScriptedPositions(), Short, TimeProvider.System));

        await Should.ThrowAsync<ArgumentException>(() => reads.ReadAsync<long>(null, (_, _) => throw new ArgumentException("bug"), default));
    }

    private sealed class ScriptedPositions : IWalPositions
    {
        public WalPosition? Replayed { get; set; } = new WalPosition(0);

        public int CatchUpAfter { get; init; } = int.MaxValue;

        public WalPosition CatchUpTo { get; init; }

        public bool Fail { get; init; }

        public bool Hang { get; init; }

        public int HangAfter { get; init; } = int.MaxValue;

        public int Asked { get; private set; }

        public Task<WalPosition> PrimaryAsync(CancellationToken ct) => Task.FromResult(new WalPosition(0));

        public Task<WalPosition?> ReplayedAsync(CancellationToken ct)
        {
            Asked++;
            if (Fail)
            {
                throw new FakeDbException();
            }

            if (Hang || Asked > HangAfter)
            {
                return HangAsync();
            }

            if (Asked > CatchUpAfter)
            {
                Replayed = CatchUpTo;
            }

            return Task.FromResult(Replayed);
        }

        private static async Task<WalPosition?> HangAsync()
        {
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return null;
        }

        public Task<ReplicaLag> LagAsync(CancellationToken ct) => Task.FromResult(new ReplicaLag(new WalPosition(0), Replayed, 0, null));
    }

    /// <summary>
    /// A clock whose timers fire only when it moves, and which moves only to the next timer due while the code under test is waiting on
    /// it. The router's waits and its measured time then come from one source, so the wait it reports is exact on any machine.
    /// </summary>
    private sealed class SteppedClock : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<Stepped> _timers = [];
        private long _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (_gate)
            {
                return _now;
            }
        }

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Stepped(this, callback, state);
            lock (_gate)
            {
                _timers.Add(timer);
            }

            timer.Change(dueTime, period);
            return timer;
        }

        /// <summary>Runs the work, and whenever it is left waiting on a timer, moves the clock to that timer and fires it.</summary>
        public async Task<T> RunAsync<T>(Func<Task<T>> work)
        {
            var task = work();
            var guard = Stopwatch.StartNew();
            while (!task.IsCompleted)
            {
                guard.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10), "the work never finished on the stepped clock");
                await Task.Delay(1);
                if (!task.IsCompleted)
                {
                    FireNext();
                }
            }

            return await task;
        }

        private void FireNext()
        {
            Stepped? due;
            lock (_gate)
            {
                due = _timers.Where(t => t.DueAt is not null).MinBy(t => t.DueAt!.Value);
                if (due is null)
                {
                    return;
                }

                _now = Math.Max(_now, due.DueAt!.Value);
                due.DueAt = due.Period is { } period ? _now + period : null;
            }

            due.Fire();
        }

        private bool Change(Stepped timer, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                if (!_timers.Contains(timer))
                {
                    return false;
                }

                timer.DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : _now + dueTime.Ticks;
                timer.Period = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero ? null : period.Ticks;
                return true;
            }
        }

        private void Remove(Stepped timer)
        {
            lock (_gate)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class Stepped(SteppedClock clock, TimerCallback callback, object? state) : ITimer
        {
            public long? DueAt { get; set; }

            public long? Period { get; set; }

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period) => clock.Change(this, dueTime, period);

            public void Dispose() => clock.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FakeDbException : DbException
    {
        public FakeDbException()
            : base("replica refused the connection")
        {
        }
    }

    private sealed class BrokenStore : IJournalStore
    {
        public Task<Lab.SharedKernel.Result<PostOutcome>> PostAsync(Lab.Ledger.Domain.Journal journal, CancellationToken ct) => throw new FakeDbException();

        public Task<long> BalanceAsync(string account, CancellationToken ct) => throw new FakeDbException();

        public Task<IReadOnlyList<Lab.Ledger.Domain.Journal>> JournalsAsync(string account, CancellationToken ct) => throw new FakeDbException();

        public Task<IReadOnlyDictionary<string, long>> BalancesAsync(string tenantId, CancellationToken ct) => throw new FakeDbException();

        public Task<Lab.Ledger.Domain.Journal?> ByReferenceAsync(string tenantId, string reference, CancellationToken ct) => throw new FakeDbException();
    }
}
