using Lab.Resilience;

namespace Lab.BuildingBlocks.Tests;

public class ResilienceTests
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private static readonly Func<Exception, bool> Transient = ex => ex is TimeoutException;

    private static RetryPolicy Retry(List<TimeSpan> waits, int attempts = 4) =>
        new(new RetryOptions(attempts, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1), Jitter: 0), (d, _) => { waits.Add(d); return Task.CompletedTask; });

    [Fact]
    public async Task A_transient_failure_is_retried_with_growing_waits_until_it_works()
    {
        var waits = new List<TimeSpan>();
        var calls = 0;

        var result = await Retry(waits).ExecuteAsync<int>(_ => ++calls < 3 ? throw new TimeoutException() : Task.FromResult(calls), Transient, default);

        result.ShouldBe(3);
        waits.Select(w => (int)w.TotalMilliseconds).ShouldBe([100, 200]);
    }

    [Fact]
    public async Task The_wait_is_capped()
    {
        var policy = Retry([], 10);

        policy.DelayFor(10).ShouldBe(TimeSpan.FromSeconds(1));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Jitter_stays_inside_its_band()
    {
        var policy = new RetryPolicy(new RetryOptions(4, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1), 0.2), random: new Random(7));

        for (var i = 0; i < 200; i++)
        {
            policy.DelayFor(1).TotalMilliseconds.ShouldBeInRange(80, 120);
        }

        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_failure_that_is_not_transient_is_not_retried()
    {
        var calls = 0;

        await Should.ThrowAsync<InvalidOperationException>(() =>
            Retry([]).ExecuteAsync<int>(_ => { calls++; throw new InvalidOperationException(); }, Transient, default));

        calls.ShouldBe(1);
    }

    [Fact]
    public async Task It_gives_up_after_the_last_attempt_and_surfaces_the_last_error()
    {
        var calls = 0;

        await Should.ThrowAsync<TimeoutException>(() =>
            Retry([], 3).ExecuteAsync<int>(_ => { calls++; throw new TimeoutException(); }, Transient, default));

        calls.ShouldBe(3);
    }

    [Fact]
    public async Task The_breaker_opens_after_consecutive_failures_and_refuses_without_calling()
    {
        var breaker = new CircuitBreaker("bank", 3, TimeSpan.FromSeconds(30), new Clock(DateTimeOffset.UnixEpoch));
        var calls = 0;
        Task<int> Fail(CancellationToken _) { calls++; throw new TimeoutException(); }

        for (var i = 0; i < 3; i++)
        {
            await Should.ThrowAsync<TimeoutException>(() => breaker.ExecuteAsync(Fail, Transient, default));
        }

        breaker.State.ShouldBe(CircuitState.Open);
        await Should.ThrowAsync<BrokenCircuitException>(() => breaker.ExecuteAsync(Fail, Transient, default));
        calls.ShouldBe(3);
    }

    [Fact]
    public async Task A_success_resets_the_count()
    {
        var breaker = new CircuitBreaker("bank", 3, TimeSpan.FromSeconds(30), new Clock(DateTimeOffset.UnixEpoch));
        Task<int> Fail(CancellationToken _) => throw new TimeoutException();

        await Should.ThrowAsync<TimeoutException>(() => breaker.ExecuteAsync(Fail, Transient, default));
        await Should.ThrowAsync<TimeoutException>(() => breaker.ExecuteAsync(Fail, Transient, default));
        await breaker.ExecuteAsync(_ => Task.FromResult(1), Transient, default);
        await Should.ThrowAsync<TimeoutException>(() => breaker.ExecuteAsync(Fail, Transient, default));

        breaker.State.ShouldBe(CircuitState.Closed);
    }

    [Fact]
    public async Task After_the_break_one_probe_decides_whether_it_closes()
    {
        var clock = new Clock(DateTimeOffset.UnixEpoch);
        var breaker = new CircuitBreaker("bank", 1, TimeSpan.FromSeconds(30), clock);
        await Should.ThrowAsync<TimeoutException>(() => breaker.ExecuteAsync<int>(_ => throw new TimeoutException(), Transient, default));
        clock.Advance(TimeSpan.FromSeconds(31));

        breaker.State.ShouldBe(CircuitState.HalfOpen);
        await Should.ThrowAsync<TimeoutException>(() => breaker.ExecuteAsync<int>(_ => throw new TimeoutException(), Transient, default));
        breaker.State.ShouldBe(CircuitState.Open);
        clock.Advance(TimeSpan.FromSeconds(31));
        await breaker.ExecuteAsync(_ => Task.FromResult(1), Transient, default);

        breaker.State.ShouldBe(CircuitState.Closed);
    }

    [Fact]
    public async Task While_the_probe_is_running_other_callers_are_refused()
    {
        var clock = new Clock(DateTimeOffset.UnixEpoch);
        var breaker = new CircuitBreaker("bank", 1, TimeSpan.FromSeconds(30), clock);
        await Should.ThrowAsync<TimeoutException>(() => breaker.ExecuteAsync<int>(_ => throw new TimeoutException(), Transient, default));
        clock.Advance(TimeSpan.FromSeconds(31));
        var release = new TaskCompletionSource<int>();

        var probe = breaker.ExecuteAsync(_ => release.Task, Transient, default);
        await Should.ThrowAsync<BrokenCircuitException>(() => breaker.ExecuteAsync(_ => Task.FromResult(1), Transient, default));
        release.SetResult(1);
        await probe;

        breaker.State.ShouldBe(CircuitState.Closed);
    }

    [Fact]
    public async Task An_open_breaker_ends_the_retries_at_once()
    {
        var breaker = new CircuitBreaker("bank", 2, TimeSpan.FromSeconds(30), new Clock(DateTimeOffset.UnixEpoch));
        var pipeline = new ResiliencePipeline(Retry([], 10), breaker, Transient);
        var calls = 0;

        await Should.ThrowAsync<BrokenCircuitException>(() => pipeline.ExecuteAsync<int>(_ => { calls++; throw new TimeoutException(); }, default));

        calls.ShouldBe(2);
    }
}
