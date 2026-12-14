using Lab.Resilience;

namespace Lab.BuildingBlocks.Tests;

public sealed class SingleFlightTests
{
    [Fact]
    public async Task Two_hundred_concurrent_misses_on_one_key_cause_exactly_one_load()
    {
        var flights = new SingleFlight<string, int>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = 0;

        async Task<int> Load(CancellationToken ct)
        {
            Interlocked.Increment(ref loads);
            await release.Task;
            return 42;
        }

        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var joined = 0;
        var callers = Enumerable.Range(0, 200)
            .Select(_ => Task.Run(async () =>
            {
                await go.Task;
                var result = flights.RunAsync("account-1", Load, CancellationToken.None);
                Interlocked.Increment(ref joined);
                return await result;
            }))
            .ToList();

        go.SetResult();
        while (Volatile.Read(ref joined) < 200)
        {
            await Task.Delay(5);
        }

        release.SetResult();
        var results = await Task.WhenAll(callers);

        loads.ShouldBe(1);
        results.ShouldAllBe(r => r == 42);
        flights.InFlight.ShouldBe(0);
    }

    [Fact]
    public async Task Different_keys_load_independently_and_a_slow_key_does_not_hold_another()
    {
        var flights = new SingleFlight<string, string>();
        var slow = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();

        Task<string> Load(string key, Task<string> value)
        {
            loads.AddOrUpdate(key, 1, (_, n) => n + 1);
            return value;
        }

        var a = flights.RunAsync("a", _ => Load("a", slow.Task), CancellationToken.None);
        var b = await flights.RunAsync("b", _ => Load("b", Task.FromResult("from b")), CancellationToken.None);

        b.ShouldBe("from b");
        a.IsCompleted.ShouldBeFalse();
        slow.SetResult("from a");
        (await a).ShouldBe("from a");
        loads["a"].ShouldBe(1);
        loads["b"].ShouldBe(1);
    }

    [Fact]
    public async Task A_failing_load_reaches_every_waiter_and_the_next_call_loads_again()
    {
        var flights = new SingleFlight<string, int>();
        var fail = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = 0;

        Task<int> Failing(CancellationToken ct)
        {
            Interlocked.Increment(ref loads);
            return fail.Task;
        }

        var waiters = Enumerable.Range(0, 50).Select(_ => flights.RunAsync("k", Failing, CancellationToken.None)).ToList();
        fail.SetException(new InvalidOperationException("store is down"));

        foreach (var waiter in waiters)
        {
            (await Should.ThrowAsync<InvalidOperationException>(waiter)).Message.ShouldBe("store is down");
        }

        loads.ShouldBe(1);
        flights.InFlight.ShouldBe(0);

        var retried = await flights.RunAsync("k", _ => { Interlocked.Increment(ref loads); return Task.FromResult(7); }, CancellationToken.None);

        retried.ShouldBe(7);
        loads.ShouldBe(2);
    }

    [Fact]
    public async Task A_loader_that_throws_before_its_first_await_still_reaches_the_caller_and_is_not_kept()
    {
        var flights = new SingleFlight<int, int>();

        await Should.ThrowAsync<TimeoutException>(() => flights.RunAsync(1, _ => throw new TimeoutException(), CancellationToken.None));

        flights.InFlight.ShouldBe(0);
        (await flights.RunAsync(1, _ => Task.FromResult(3), CancellationToken.None)).ShouldBe(3);
    }

    [Fact]
    public async Task A_waiter_that_cancels_stops_waiting_without_cancelling_the_shared_load()
    {
        var flights = new SingleFlight<string, int>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loaderToken = new CancellationToken(true);

        async Task<int> Load(CancellationToken ct)
        {
            loaderToken = ct;
            await release.Task;
            ct.ThrowIfCancellationRequested();
            return 9;
        }

        using var impatient = new CancellationTokenSource();
        var leader = flights.RunAsync("k", Load, impatient.Token);
        var patient = flights.RunAsync("k", Load, CancellationToken.None);

        await impatient.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(leader);
        patient.IsCompleted.ShouldBeFalse();

        release.SetResult();

        (await patient).ShouldBe(9);
        loaderToken.IsCancellationRequested.ShouldBeFalse();
        loaderToken.CanBeCanceled.ShouldBeFalse();
    }

    [Fact]
    public void Jitter_stays_within_twenty_percent_of_the_ttl_and_uses_the_whole_band()
    {
        var ttl = TimeSpan.FromSeconds(5);
        var random = new Random(20261214);
        var samples = Enumerable.Range(0, 100_000).Select(_ => TtlJitter.Apply(ttl, TtlJitter.DefaultSpread, random)).ToList();

        var low = TimeSpan.FromSeconds(4);
        var high = TimeSpan.FromSeconds(6);
        samples.ShouldAllBe(s => s >= low && s < high);
        samples.Min().ShouldBeLessThan(TimeSpan.FromSeconds(4.05));
        samples.Max().ShouldBeGreaterThan(TimeSpan.FromSeconds(5.95));
        samples.Count(s => s < ttl).ShouldBeInRange(48_000, 52_000);
    }

    [Fact]
    public void Jitter_honours_a_configured_spread_and_zero_turns_it_off()
    {
        var ttl = TimeSpan.FromMilliseconds(1000);
        var random = new Random(7);
        var low = TimeSpan.FromMilliseconds(950);
        var high = TimeSpan.FromMilliseconds(1050);

        Enumerable.Range(0, 10_000).Select(_ => TtlJitter.Apply(ttl, 0.05, random)).ShouldAllBe(s => s >= low && s < high);
        TtlJitter.Apply(ttl, 0, random).ShouldBe(ttl);
        TtlJitter.Apply(TimeSpan.Zero, 0.2, random).ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public void A_spread_outside_zero_to_one_is_refused()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => TtlJitter.Apply(TimeSpan.FromSeconds(1), -0.1, null));
        Should.Throw<ArgumentOutOfRangeException>(() => TtlJitter.Apply(TimeSpan.FromSeconds(1), 1.0, null));
    }
}
