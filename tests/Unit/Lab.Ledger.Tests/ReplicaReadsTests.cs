using System.Data.Common;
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
        var route = await new ReadYourWritesRouter(positions, new(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(5)), TimeProvider.System)
            .RouteAsync(At("0/300"), default);

        route.Source.ShouldBe(ReadSource.Replica);
        route.Reason.ShouldBe(ReadReasons.CaughtUp);
        positions.Asked.ShouldBe(4);
        route.Waited.ShouldBeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task A_replica_that_stays_behind_sends_the_read_to_the_primary_after_the_bound()
    {
        var positions = new ScriptedPositions { Replayed = At("0/100") };
        var route = await new ReadYourWritesRouter(positions, Short, TimeProvider.System).RouteAsync(At("0/200"), default);

        route.Source.ShouldBe(ReadSource.Primary);
        route.Reason.ShouldBe(ReadReasons.ReplicaBehind);
        route.Waited.ShouldBeGreaterThanOrEqualTo(Short.MaxWait);
        route.Waited.ShouldBeLessThan(TimeSpan.FromSeconds(2));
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
        var route = await new ReadYourWritesRouter(positions, Short, TimeProvider.System).RouteAsync(At("0/200"), default)
            .WaitAsync(TimeSpan.FromSeconds(5));

        route.Source.ShouldBe(ReadSource.Primary);
        route.Reason.ShouldBe(ReadReasons.ReplicaBehind);
        route.Waited.ShouldBeGreaterThanOrEqualTo(Short.MaxWait);
        route.Waited.ShouldBeLessThan(TimeSpan.FromSeconds(2));
        positions.Asked.ShouldBe(3);
    }

    [Fact]
    public async Task A_replica_that_hangs_instead_of_refusing_still_costs_at_most_the_wait()
    {
        var positions = new ScriptedPositions { Hang = true };
        var route = await new ReadYourWritesRouter(positions, Short, TimeProvider.System).RouteAsync(At("0/200"), default)
            .WaitAsync(TimeSpan.FromSeconds(5));

        route.Source.ShouldBe(ReadSource.Primary);
        route.Reason.ShouldBe(ReadReasons.ReplicaUnavailable);
        route.Waited.ShouldBeGreaterThanOrEqualTo(Short.MaxWait);
        route.Waited.ShouldBeLessThan(TimeSpan.FromSeconds(2));
        positions.Asked.ShouldBe(1);
    }

    /// <summary>The system clock with timers that fire early, at nine tenths of their due time, the way a real timer may by a fraction of a millisecond.</summary>
    private sealed class EarlyTimers : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            System.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : dueTime * 0.9, period);
    }

    public static TheoryData<bool, string> TimeoutsThatFallBack() => new()
    {
        { false, ReadReasons.ReplicaBehind },
        { true, ReadReasons.ReplicaUnavailable },
    };

    /// <summary>
    /// A timer that fires before the clock says the wait is over must not cut the wait short: a timeout is only reported once the whole
    /// wait has passed on the clock, both for a replica that answered behind and for one that hangs from the first question.
    /// </summary>
    [Theory]
    [MemberData(nameof(TimeoutsThatFallBack))]
    public async Task A_timer_that_fires_early_still_falls_back_only_after_the_whole_wait(bool hangs, string reason)
    {
        var positions = new ScriptedPositions { Replayed = At("0/100"), Hang = hangs, HangAfter = 2 };
        var route = await new ReadYourWritesRouter(positions, Short, new EarlyTimers()).RouteAsync(At("0/200"), default)
            .WaitAsync(TimeSpan.FromSeconds(5));

        route.Source.ShouldBe(ReadSource.Primary);
        route.Reason.ShouldBe(reason);
        route.Waited.ShouldBeGreaterThanOrEqualTo(Short.MaxWait);
        route.Waited.ShouldBeLessThan(TimeSpan.FromSeconds(2));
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
