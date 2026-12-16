using System.Diagnostics;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.Projections;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.BuildingBlocks.Tests;

public sealed class LeaderElectionTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan RenewEvery = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan RetryEvery = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan SafetyMargin = Options("any").SafetyMargin;
    private static readonly TimeSpan KillAt = RenewEvery * 2 + TimeSpan.FromMilliseconds(70);
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    private static LeadershipOptions Options(string holder) =>
        new("test", holder, Ttl, RenewEvery, RetryEvery);

    private static LeaderElection Election(ILeaseStore leases, string holder) =>
        new(leases, Options(holder), TimeProvider.System, NullLoggerFactory.Instance);

    private static async Task Until(Func<bool> condition, TimeSpan timeout, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > timeout)
            {
                throw new TimeoutException($"Timed out waiting until {what}.");
            }

            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Lease_store_hands_out_one_lease_at_a_time_and_a_growing_token()
    {
        var time = new ManualClock();
        var leases = new InMemoryLeaseStore(time);

        var a = await leases.TryAcquireAsync("r", "a", TimeSpan.FromSeconds(10), default);
        a.ShouldNotBeNull();
        (await leases.TryAcquireAsync("r", "b", TimeSpan.FromSeconds(10), default)).ShouldBeNull();

        time.Advance(TimeSpan.FromSeconds(11));
        (await leases.RenewAsync(a, TimeSpan.FromSeconds(10), default)).ShouldBeFalse();
        var b = await leases.TryAcquireAsync("r", "b", TimeSpan.FromSeconds(10), default);

        b.ShouldNotBeNull();
        b.Token.ShouldBeGreaterThan(a.Token);
        await leases.ReleaseAsync(a, default);
        (await leases.TryAcquireAsync("r", "c", TimeSpan.FromSeconds(10), default)).ShouldBeNull();
        await leases.ReleaseAsync(b, default);
        (await leases.TryAcquireAsync("r", "c", TimeSpan.FromSeconds(10), default))!.Token.ShouldBe(b.Token + 1);
    }

    [Fact]
    public async Task Only_one_of_two_electors_leads_while_the_leader_keeps_renewing()
    {
        var clock = new SteppedClock();
        var shared = new InMemoryLeaseStore(clock);
        var leasesA = new CountingLeaseStore(shared, clock);
        var leasesB = new CountingLeaseStore(shared, clock);
        var a = new LeaderElection(leasesA, Options("a"), clock, NullLoggerFactory.Instance).For("role")!;
        var b = new LeaderElection(leasesB, Options("b"), clock, NullLoggerFactory.Instance).For("role")!;
        var renewEvery = Options("a").RenewEvery;
        using var stop = new CancellationTokenSource();
        var runA = a.RunAsync((_, ct) => Task.Delay(Timeout.Infinite, ct), stop.Token);
        await Until(() => a.IsLeader, TimeSpan.FromSeconds(5), "a leads");
        var runB = b.RunAsync((_, ct) => Task.Delay(Timeout.Infinite, ct), stop.Token);
        await Until(() => leasesB.Acquires == 1 && clock.Armed == 2, TimeSpan.FromSeconds(5), "b campaigns and both wait on the clock");

        var rounds = (int)(Ttl * 3 / renewEvery);
        for (var round = 1; round <= rounds; round++)
        {
            var triesBefore = leasesB.Acquires;
            clock.Advance(renewEvery);
            await Until(
                () => leasesA.Renewals == round && leasesB.Acquires > triesBefore && clock.Armed == 2,
                TimeSpan.FromSeconds(5),
                $"a renews and b campaigns again in round {round}");
        }

        a.IsLeader.ShouldBeTrue();
        b.IsLeader.ShouldBeFalse();
        leasesA.Acquires.ShouldBe(1);
        await stop.CancelAsync();
        await Task.WhenAll(runA, runB);
    }

    [Fact]
    public async Task Follower_takes_over_within_the_lease_after_the_leader_dies_without_releasing()
    {
        var clock = new SteppedClock();
        var shared = new InMemoryLeaseStore(clock);
        var dying = new KillableLeaseStore(shared);
        var leasesA = new CountingLeaseStore(dying, clock);
        var leasesB = new CountingLeaseStore(shared, clock);
        var a = new LeaderElection(leasesA, Options("a"), clock, NullLoggerFactory.Instance).For("role")!;
        var b = new LeaderElection(leasesB, Options("b"), clock, NullLoggerFactory.Instance).For("role")!;
        var duel = new Duel(clock, (a, leasesA), (b, leasesB));
        using var stop = new CancellationTokenSource();
        var runA = a.RunAsync((_, ct) => Task.Delay(Timeout.Infinite, ct), stop.Token);
        await Until(() => a.IsLeader && clock.Armed == 1, HangGuard, "a leads and waits to renew");
        var tokenA = a.Current!.Token;
        var runB = b.RunAsync((_, ct) => Task.Delay(Timeout.Infinite, ct), stop.Token);
        await Until(() => leasesB.Acquires == 1 && clock.Armed == 2, HangGuard, "b campaigns and both wait on the clock");

        await duel.RunUntilAsync(KillAt, () => clock.Armed == 2);
        leasesA.Renewals.ShouldBe(2);
        b.IsLeader.ShouldBeFalse();

        dying.Kill();
        var takeover = await duel.WaitForTakeoverAsync(() => clock.Armed == 2);

        takeover.AssertWithinTheLease();
        b.Current!.Token.ShouldBeGreaterThan(tokenA);
        await duel.RunUntilAsync(clock.Now + Ttl, () => clock.Armed == 2);
        b.IsLeader.ShouldBeTrue();
        a.IsLeader.ShouldBeFalse();
        leasesB.Renewals.ShouldBeGreaterThan(0);
        await stop.CancelAsync();
        await Task.WhenAll(runA, runB);
    }

    [Fact]
    public async Task A_stale_token_cannot_write_a_checkpoint_a_newer_token_already_claimed()
    {
        var store = new InMemoryReadModelStore<Counter>();
        using (ProjectionFence.Enter(1))
        {
            await store.ApplyAsync("p", 10, "x", c => new Counter((c?.Total ?? 0) + 1), default);
        }

        using (ProjectionFence.Enter(2))
        {
            (await store.GetCheckpointAsync("p", default)).ShouldBe(10);
        }

        using (ProjectionFence.Enter(1))
        {
            await Should.ThrowAsync<FencedWriteRejectedException>(() => store.ApplyAsync("p", 11, "x", c => new Counter(c!.Total + 1), default));
            await Should.ThrowAsync<FencedWriteRejectedException>(() => store.CheckpointAsync("p", 11, default));
            await Should.ThrowAsync<FencedWriteRejectedException>(() => store.ResetAsync("p", default));
        }

        (await store.GetAsync("x", default))!.Total.ShouldBe(1);
        (await store.GetCheckpointAsync("p", default)).ShouldBe(10);
    }

    [Fact]
    public async Task A_new_leader_that_only_read_the_checkpoint_already_fences_off_the_old_leader()
    {
        var store = new InMemoryReadModelStore<Counter>();
        var checkpoints = new InMemoryCheckpointStore();
        using (ProjectionFence.Enter(1))
        {
            await store.ApplyAsync("p", 10, "x", c => new Counter((c?.Total ?? 0) + 1), default);
            await checkpoints.SaveAsync("q", 10, default);
        }

        using (ProjectionFence.Enter(2))
        {
            (await store.GetCheckpointAsync("p", default)).ShouldBe(10);
            (await checkpoints.GetAsync("q", default)).ShouldBe(10);
        }

        using (ProjectionFence.Enter(1))
        {
            await Should.ThrowAsync<FencedWriteRejectedException>(() => store.ApplyAsync("p", 11, "x", c => new Counter(c!.Total + 1), default));
            await Should.ThrowAsync<FencedWriteRejectedException>(() => checkpoints.SaveAsync("q", 11, default));
        }

        (await store.GetAsync("x", default))!.Total.ShouldBe(1);
        (await store.GetCheckpointAsync("p", default)).ShouldBe(10);
        (await checkpoints.GetAsync("q", default)).ShouldBe(10);
    }

    [Fact]
    public async Task A_leader_whose_projection_a_newer_token_claimed_refuses_the_rebuild_and_keeps_the_read_model()
    {
        var events = new InMemoryEventStore();
        var store = new InMemoryReadModelStore<Counter>();
        var host = Host(events, new CountingProjection(store), Election(new InMemoryLeaseStore(TimeProvider.System), "a"));
        using var stop = new CancellationTokenSource();
        await host.StartAsync(stop.Token);
        await Until(() => host.IsActive, TimeSpan.FromSeconds(5), "a projects");
        await AppendAsync(events, 2);
        await Until(() => store.GetAsync("total", default).Result?.Total == 2, TimeSpan.FromSeconds(5), "two events projected");

        using (ProjectionFence.Enter(host.FencingToken!.Value + 1))
        {
            await store.GetCheckpointAsync(CountingProjection.ProjectionName, default);
        }

        await Should.ThrowAsync<NotLeaderException>(() => host.RebuildAsync(CountingProjection.ProjectionName, default));
        (await store.GetAsync("total", default))!.Total.ShouldBe(2);
        await host.StopAsync(default);
    }

    [Fact]
    public async Task Projection_host_runs_on_the_leader_only_and_the_follower_resumes_after_the_leader_dies()
    {
        var clock = new SteppedClock();
        var events = new InMemoryEventStore();
        var store = new InMemoryReadModelStore<Counter>();
        var shared = new InMemoryLeaseStore(clock);
        var dying = new KillableLeaseStore(shared);
        var leasesA = new CountingLeaseStore(dying, clock);
        var leasesB = new CountingLeaseStore(shared, clock);
        var electionA = new LeaderElection(leasesA, Options("a"), clock, NullLoggerFactory.Instance);
        var electionB = new LeaderElection(leasesB, Options("b"), clock, NullLoggerFactory.Instance);
        var a = electionA.For(ProjectionHost.Role)!;
        var b = electionB.For(ProjectionHost.Role)!;
        var hostA = Host(events, new CountingProjection(store), electionA);
        var hostB = Host(events, new CountingProjection(store), electionB);
        var duel = new Duel(clock, (a, leasesA), (b, leasesB), hostA, hostB);
        bool Settled() => clock.Armed == 2 && hostA.IsActive == a.IsLeader && hostB.IsActive == b.IsLeader;
        using var stop = new CancellationTokenSource();
        await hostA.StartAsync(stop.Token);
        await Until(() => hostA.IsActive && clock.Armed == 1, HangGuard, "a projects and waits to renew");
        var tokenA = a.Current!.Token;
        hostA.FencingToken.ShouldBe(tokenA);
        await hostB.StartAsync(stop.Token);
        await Until(() => leasesB.Acquires == 1 && clock.Armed == 2, HangGuard, "b campaigns and both wait on the clock");

        await AppendAsync(events, 3);
        await Until(() => Total(store) == 3, HangGuard, "three events projected");
        hostB.IsActive.ShouldBeFalse();
        hostB.FencingToken.ShouldBeNull();
        await Should.ThrowAsync<NotLeaderException>(() => hostB.RebuildAsync(CountingProjection.ProjectionName, default));
        await duel.RunUntilAsync(KillAt, Settled);
        leasesA.Renewals.ShouldBe(2);
        hostB.IsActive.ShouldBeFalse();

        dying.Kill();
        var takeover = await duel.WaitForTakeoverAsync(Settled);

        takeover.AssertWithinTheLease();
        hostA.IsActive.ShouldBeFalse();
        hostA.FencingToken.ShouldBeNull();
        var tokenB = b.Current!.Token;
        tokenB.ShouldBeGreaterThan(tokenA);
        hostB.FencingToken.ShouldBe(tokenB);
        await AppendAsync(events, 2);
        await Until(() => Total(store) == 5, HangGuard, "five events projected");
        await duel.RunUntilAsync(clock.Now + Ttl, Settled);
        Total(store).ShouldBe(5);
        (await store.GetCheckpointAsync(CountingProjection.ProjectionName, default)).ShouldBe(4);
        hostB.IsActive.ShouldBeTrue();
        hostB.FencingToken.ShouldBe(tokenB);
        await hostA.StopAsync(default);
        await hostB.StopAsync(default);
    }

    [Fact]
    public async Task A_leader_paused_mid_write_loses_the_lease_and_its_late_write_is_fenced_off()
    {
        var clock = new SteppedClock();
        var events = new InMemoryEventStore();
        var store = new InMemoryReadModelStore<Counter>();
        var shared = new InMemoryLeaseStore(clock);
        var dying = new KillableLeaseStore(shared);
        var leasesA = new CountingLeaseStore(dying, clock);
        var leasesB = new CountingLeaseStore(shared, clock);
        var electionA = new LeaderElection(leasesA, Options("a"), clock, NullLoggerFactory.Instance);
        var electionB = new LeaderElection(leasesB, Options("b"), clock, NullLoggerFactory.Instance);
        var a = electionA.For(ProjectionHost.Role)!;
        var b = electionB.For(ProjectionHost.Role)!;
        var paused = new CountingProjection(store) { PauseBeforeWrite = true };
        var hostA = Host(events, paused, electionA);
        var hostB = Host(events, new CountingProjection(store), electionB);
        var duel = new Duel(clock, (a, leasesA), (b, leasesB), hostA, hostB);
        bool Settled() => clock.Armed == 2 && hostA.IsActive == a.IsLeader && hostB.IsActive == b.IsLeader;
        bool SettledWhileAWaitsOnItsWrite() => clock.Armed == (a.IsLeader ? 2 : 1) && hostA.IsActive == a.IsLeader && hostB.IsActive == b.IsLeader;
        using var stop = new CancellationTokenSource();
        await hostA.StartAsync(stop.Token);
        await Until(() => hostA.IsActive && clock.Armed == 1, HangGuard, "a projects and waits to renew");
        var tokenA = a.Current!.Token;
        await hostB.StartAsync(stop.Token);
        await Until(() => leasesB.Acquires == 1 && clock.Armed == 2, HangGuard, "b campaigns and both wait on the clock");

        await AppendAsync(events, 1);
        await paused.Paused.Task.WaitAsync(HangGuard);
        await duel.RunUntilAsync(KillAt, Settled);
        leasesA.Renewals.ShouldBe(2);
        Total(store).ShouldBeNull();

        dying.Kill();
        var takeover = await duel.WaitForTakeoverAsync(SettledWhileAWaitsOnItsWrite);

        takeover.AssertWithinTheLease();
        hostA.IsActive.ShouldBeFalse();
        hostA.FencingToken.ShouldBe(tokenA);
        paused.LateWrite.Task.IsCompleted.ShouldBeFalse();
        var tokenB = b.Current!.Token;
        tokenB.ShouldBeGreaterThan(tokenA);
        await Until(() => Total(store) == 1, HangGuard, "b projected the event");

        paused.Resume.SetResult();
        var late = await paused.LateWrite.Task.WaitAsync(HangGuard);

        late.ShouldBeOfType<FencedWriteRejectedException>().Token.ShouldBe(tokenA);
        Total(store).ShouldBe(1);
        await Until(Settled, HangGuard, "a ends its fenced term and campaigns again");
        hostA.FencingToken.ShouldBeNull();
        await duel.RunUntilAsync(clock.Now + Ttl, Settled);
        b.IsLeader.ShouldBeTrue();
        hostB.FencingToken.ShouldBe(tokenB);
        Total(store).ShouldBe(1);
        (await store.GetCheckpointAsync(CountingProjection.ProjectionName, default)).ShouldBe(0);
        await hostA.StopAsync(default);
        await hostB.StopAsync(default);
    }

    private static ProjectionHost Host(InMemoryEventStore events, IProjection projection, LeaderElection election) =>
        new([new ProjectionRegistration(projection, "tick")], events, NullLogger<ProjectionHost>.Instance, election);

    private static async Task AppendAsync(InMemoryEventStore events, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await events.AppendAsync(
                StreamId.For("tick", Guid.NewGuid()), ExpectedRevision.NoStream,
                [new NewEvent(new Ticked(Guid.NewGuid(), DateTimeOffset.UtcNow), EventMetadata.Empty)], default);
        }
    }

    private static long? Total(InMemoryReadModelStore<Counter> store) => store.GetAsync("total", default).Result?.Total;

    /// <summary>The second leader of the pair takes over once the store lets the first one's lease go, never earlier and at most one retry later.</summary>
    private sealed record Takeover(TimeSpan KilledAt, TimeSpan LastRenewal, TimeSpan SteppedDownAt, TimeSpan TakenAt)
    {
        public void AssertWithinTheLease()
        {
            SteppedDownAt.ShouldBeLessThanOrEqualTo(LastRenewal + Ttl - SafetyMargin, "the old leader steps down by its own clock before the store can expire its lease");
            TakenAt.ShouldBeGreaterThanOrEqualTo(LastRenewal + Ttl, "the follower cannot take a lease the store still holds");
            TakenAt.ShouldBeLessThanOrEqualTo(LastRenewal + Ttl + RetryEvery, "the follower takes the lease at its first retry after the store expires it");
            (TakenAt - KilledAt).ShouldBeLessThanOrEqualTo(Ttl + RetryEvery, "the follower takes over within the lease plus one retry after the leader dies");
            SteppedDownAt.ShouldBeLessThan(TakenAt);
        }
    }

    /// <summary>
    /// A leader and a follower on one stepped clock. Every step stops at the next armed timer, waits until both electors and their hosts
    /// settle, and checks that they never act as leaders together and that a leader never outlives its last renewal minus the margin.
    /// </summary>
    private sealed class Duel(
        SteppedClock clock,
        (LeaderElector Elector, CountingLeaseStore Leases) leader,
        (LeaderElector Elector, CountingLeaseStore Leases) follower,
        ProjectionHost? leaderHost = null,
        ProjectionHost? followerHost = null)
    {
        private TimeSpan? _steppedDownAt;

        public async Task RunUntilAsync(TimeSpan until, Func<bool> settled)
        {
            while (clock.Now < until)
            {
                await StepAsync(settled);
            }
        }

        public async Task<Takeover> WaitForTakeoverAsync(Func<bool> settled)
        {
            var killedAt = clock.Now;
            var lastRenewal = leader.Leases.LastGrantAt;
            while (!follower.Elector.IsLeader)
            {
                clock.Now.ShouldBeLessThanOrEqualTo(lastRenewal + Ttl + RetryEvery, "the follower has not taken over within the lease plus one retry");
                await StepAsync(settled);
            }

            _steppedDownAt.ShouldNotBeNull("the old leader never stepped down");
            return new Takeover(killedAt, lastRenewal, _steppedDownAt.Value, follower.Leases.LastGrantAt);
        }

        private async Task StepAsync(Func<bool> settled)
        {
            var wasLeading = leader.Elector.IsLeader;
            clock.Advance(clock.NextDueIn is { } due && due < Step ? due : Step);
            await Until(settled, HangGuard, $"both electors settle at {clock.Now.TotalMilliseconds} ms of simulated time");
            Check();
            if (wasLeading && !leader.Elector.IsLeader)
            {
                _steppedDownAt ??= clock.Now;
            }
        }

        private void Check()
        {
            var now = clock.Now;
            (leader.Elector.IsLeader && follower.Elector.IsLeader).ShouldBeFalse($"both electors lead at {now.TotalMilliseconds} ms");
            foreach (var (elector, leases) in new[] { leader, follower })
            {
                if (elector.IsLeader)
                {
                    now.ShouldBeLessThan(leases.LastGrantAt + Ttl - SafetyMargin, $"{elector.Current?.Holder} still leads after its last renewal ran out by its own clock");
                }
            }

            if (leaderHost is null || followerHost is null)
            {
                return;
            }

            (leaderHost.IsActive && followerHost.IsActive).ShouldBeFalse($"both hosts project at {now.TotalMilliseconds} ms");
            foreach (var (host, elector) in new[] { (leaderHost, leader.Elector), (followerHost, follower.Elector) })
            {
                host.IsActive.ShouldBe(elector.IsLeader);
                if (host.IsActive)
                {
                    host.FencingToken.ShouldBe(elector.Current!.Token);
                }
            }
        }
    }
    [EventType("leader-test.ticked.v1")]
    private sealed record Ticked(Guid EventId, DateTimeOffset OccurredAt) : IDomainEvent;

    private sealed record Counter(long Total);

    private sealed class CountingProjection(InMemoryReadModelStore<Counter> store) : IProjection
    {
        public const string ProjectionName = "counting";

        public bool PauseBeforeWrite { get; init; }

        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<Exception?> LateWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Name => ProjectionName;

        public Task<long?> GetCheckpointAsync(CancellationToken ct) => store.GetCheckpointAsync(Name, ct);

        public async Task ApplyAsync(SubscribedEvent e, CancellationToken ct)
        {
            if (!PauseBeforeWrite)
            {
                await store.ApplyAsync(Name, e.Position, "total", c => new Counter((c?.Total ?? 0) + 1), ct);
                return;
            }

            Paused.TrySetResult();
            await Resume.Task;
            try
            {
                await store.ApplyAsync(Name, e.Position, "total", c => new Counter((c?.Total ?? 0) + 1), CancellationToken.None);
                LateWrite.TrySetResult(null);
            }
            catch (Exception ex)
            {
                LateWrite.TrySetResult(ex);
                throw;
            }
        }

        public Task ResetAsync(CancellationToken ct) => store.ResetAsync(Name, ct);
    }

    /// <summary>
    /// Counts what one elector asks of the shared lease store, failed attempts included, so a test can wait for each renewal and each
    /// campaign, and remembers when the last acquire or renewal that succeeded was sent.
    /// </summary>
    private sealed class CountingLeaseStore(ILeaseStore inner, SteppedClock clock) : ILeaseStore
    {
        private int _acquires;
        private int _renewals;
        private long _lastGrantAt;

        public int Acquires => Volatile.Read(ref _acquires);

        public int Renewals => Volatile.Read(ref _renewals);

        public TimeSpan LastGrantAt => TimeSpan.FromTicks(Interlocked.Read(ref _lastGrantAt));

        public async Task<LeaseGrant?> TryAcquireAsync(string resource, string holder, TimeSpan ttl, CancellationToken ct)
        {
            var sentAt = clock.Now;
            try
            {
                var grant = await inner.TryAcquireAsync(resource, holder, ttl, ct);
                if (grant is not null)
                {
                    Interlocked.Exchange(ref _lastGrantAt, sentAt.Ticks);
                }

                return grant;
            }
            finally
            {
                Interlocked.Increment(ref _acquires);
            }
        }

        public async Task<bool> RenewAsync(LeaseGrant grant, TimeSpan ttl, CancellationToken ct)
        {
            var sentAt = clock.Now;
            try
            {
                var renewed = await inner.RenewAsync(grant, ttl, ct);
                if (renewed)
                {
                    Interlocked.Exchange(ref _lastGrantAt, sentAt.Ticks);
                }

                return renewed;
            }
            finally
            {
                Interlocked.Increment(ref _renewals);
            }
        }

        public Task ReleaseAsync(LeaseGrant grant, CancellationToken ct) => inner.ReleaseAsync(grant, ct);
    }

    /// <summary>
    /// A clock that moves only when the test advances it, timers included, so the electors and the lease store share one notion of time
    /// and a busy machine cannot let a lease expire between two renewals the test is waiting for.
    /// </summary>
    private sealed class SteppedClock : TimeProvider
    {
        private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private readonly Lock _gate = new();
        private readonly List<SteppedTimer> _timers = [];
        private long _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return Start.AddTicks(_now);
            }
        }

        public override long GetTimestamp()
        {
            lock (_gate)
            {
                return _now;
            }
        }

        public TimeSpan Now => TimeSpan.FromTicks(GetTimestamp());

        /// <summary>How long until the earliest armed timer fires, or null when none is armed.</summary>
        public TimeSpan? NextDueIn
        {
            get
            {
                lock (_gate)
                {
                    return _timers.Where(t => t.DueAt is not null).Select(t => (long?)t.DueAt!.Value - _now).Min() is { } ticks ? TimeSpan.FromTicks(ticks) : null;
                }
            }
        }

        /// <summary>How many timers are waiting to fire.</summary>
        public int Armed
        {
            get
            {
                lock (_gate)
                {
                    return _timers.Count(t => t.DueAt is not null);
                }
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new SteppedTimer(this, callback, state);
            lock (_gate)
            {
                _timers.Add(timer);
            }

            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            long until;
            lock (_gate)
            {
                until = _now + by.Ticks;
            }

            while (true)
            {
                SteppedTimer? due;
                lock (_gate)
                {
                    due = _timers.Where(t => t.DueAt <= until).MinBy(t => t.DueAt!.Value);
                    if (due is null)
                    {
                        _now = until;
                        return;
                    }

                    _now = due.DueAt!.Value;
                    due.DueAt = due.Period is { } period ? _now + period : null;
                }

                due.Fire();
            }
        }

        private bool Change(SteppedTimer timer, TimeSpan dueTime, TimeSpan period)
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

        private void Remove(SteppedTimer timer)
        {
            lock (_gate)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class SteppedTimer(SteppedClock clock, TimerCallback callback, object? state) : ITimer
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

    /// <summary>Stands in for a replica that dies or is cut off: once killed, it can no longer reach the lease store, and it never releases.</summary>
    private sealed class KillableLeaseStore(ILeaseStore inner) : ILeaseStore
    {
        private volatile bool _dead;

        public void Kill() => _dead = true;

        public Task<LeaseGrant?> TryAcquireAsync(string resource, string holder, TimeSpan ttl, CancellationToken ct) =>
            _dead ? throw new TimeoutException("dead") : inner.TryAcquireAsync(resource, holder, ttl, ct);

        public Task<bool> RenewAsync(LeaseGrant grant, TimeSpan ttl, CancellationToken ct) =>
            _dead ? throw new TimeoutException("dead") : inner.RenewAsync(grant, ttl, ct);

        public Task ReleaseAsync(LeaseGrant grant, CancellationToken ct) =>
            _dead ? throw new TimeoutException("dead") : inner.ReleaseAsync(grant, ct);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
