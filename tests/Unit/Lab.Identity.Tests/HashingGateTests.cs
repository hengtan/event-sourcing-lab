using System.Diagnostics;
using Lab.Auth;
using Lab.SharedKernel;
using Xunit.Abstractions;

namespace Lab.Identity.Tests;

public sealed class HashingGateTests(ITestOutputHelper output)
{
    private const string Password = "a long enough password";

    private static async Task Until(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            deadline.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10), "the condition never became true");
            await Task.Delay(5);
        }
    }

    private static Task<Result<int>> Hold(HashingGate gate, ManualResetEventSlim release) =>
        Task.Run(() => gate.RunAsync(() => release.Wait(TimeSpan.FromSeconds(30)) ? 1 : 0, CancellationToken.None));

    [Theory]
    [InlineData(8, 512, 65_536, 8)]
    [InlineData(32, 512, 65_536, 8)]
    [InlineData(4, 512, 19_456, 4)]
    [InlineData(16, 100, 65_536, 1)]
    [InlineData(0, 0, 65_536, 1)]
    public void Slots_are_the_smaller_of_the_cores_and_the_memory_budget_over_one_hash(int cores, long budgetMiB, int memoryKiB, int expected) =>
        HashingGateSettings.SlotsFor(cores, budgetMiB * 1024 * 1024, new Argon2Parameters(memoryKiB, 3, 1)).ShouldBe(expected);

    [Fact]
    public async Task No_more_than_the_configured_hashes_ever_run_at_once()
    {
        using var gate = new HashingGate(new HashingGateSettings(2, 64, TimeSpan.FromSeconds(30), 1));

        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => gate.RunAsync(() =>
        {
            Thread.Sleep(10);
            return gate.Running;
        }, CancellationToken.None))));

        results.ShouldAllBe(r => r.IsSuccess && r.Value <= 2);
        gate.PeakRunning.ShouldBe(2);
        gate.Refused.ShouldBe(0);
    }

    [Fact]
    public async Task With_every_slot_busy_and_the_queue_full_the_next_caller_is_refused_at_once_with_a_retry_hint()
    {
        using var gate = new HashingGate(new HashingGateSettings(1, 1, TimeSpan.FromSeconds(30), 3));
        using var release = new ManualResetEventSlim();
        var running = Hold(gate, release);
        await Until(() => gate.Running == 1);
        var queued = Task.Run(() => gate.RunAsync(() => 2, CancellationToken.None));
        await Until(() => gate.Queued == 1);

        var ran = false;
        var watch = Stopwatch.StartNew();
        var refused = await gate.RunAsync(() => ran = true, CancellationToken.None);
        watch.Stop();

        refused.IsFailure.ShouldBeTrue();
        refused.Error.Code.ShouldBe(HashingGate.SaturatedCode);
        refused.Error.Type.ShouldBe(ErrorType.Unavailable);
        refused.Error.RetryAfter.ShouldBe(TimeSpan.FromSeconds(3));
        ran.ShouldBeFalse();
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(1));

        release.Set();
        (await running).Value.ShouldBe(1);
        (await queued).Value.ShouldBe(2);
        gate.Queued.ShouldBe(0);
    }

    [Fact]
    public async Task A_queued_caller_that_waits_past_the_queue_wait_is_refused()
    {
        using var gate = new HashingGate(new HashingGateSettings(1, 4, TimeSpan.FromMilliseconds(100), 1));
        using var release = new ManualResetEventSlim();
        var running = Hold(gate, release);
        await Until(() => gate.Running == 1);

        var late = await gate.RunAsync(() => 2, CancellationToken.None);

        late.Error.Code.ShouldBe(HashingGate.SaturatedCode);
        gate.Queued.ShouldBe(0);
        release.Set();
        await running;
    }

    [Fact]
    public async Task Work_that_throws_gives_its_slot_back()
    {
        using var gate = new HashingGate(new HashingGateSettings(1, 0, TimeSpan.Zero, 1));

        await Should.ThrowAsync<FormatException>(() => gate.RunAsync<int>(() => throw new FormatException("a malformed stored hash"), CancellationToken.None));

        gate.Running.ShouldBe(0);
        (await gate.RunAsync(() => 7, CancellationToken.None)).Value.ShouldBe(7);
    }

    [Fact]
    public async Task A_caller_that_gives_up_while_queued_leaves_the_queue_and_never_runs()
    {
        using var gate = new HashingGate(new HashingGateSettings(1, 4, TimeSpan.FromSeconds(30), 1));
        using var release = new ManualResetEventSlim();
        var running = Hold(gate, release);
        await Until(() => gate.Running == 1);
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var ran = false;

        await Should.ThrowAsync<OperationCanceledException>(() => gate.RunAsync(() => ran = true, caller.Token));

        ran.ShouldBeFalse();
        gate.Queued.ShouldBe(0);
        release.Set();
        await running;
    }

    [Fact]
    public async Task A_sign_in_refused_by_the_gate_is_a_503_shaped_error_that_counts_no_failed_attempt()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var outbox = new InMemoryEmailSender();
        using var gate = new HashingGate(new HashingGateSettings(1, 0, TimeSpan.Zero, 2));
        var store = new InMemoryCustomerStore();
        var identity = new IdentityService(
            store, new TokenIssuer(new AuthSettings(new string('k', 48)), clock), clock, emailSender: outbox, passwords: TestHashers.Fast, hashingGate: gate);
        var id = await identity.RegisterConfirmedAsync(outbox, "ana@example.com", Password);
        using var release = new ManualResetEventSlim();
        var busy = Hold(gate, release);
        await Until(() => gate.Running == 1);

        for (var i = 0; i < IdentityService.MaxFailedAttempts + 1; i++)
        {
            var refused = await identity.LoginAsync("ana@example.com", "a wrong password, many times", null, CancellationToken.None);
            refused.Error.Code.ShouldBe(HashingGate.SaturatedCode);
            refused.Error.RetryAfter.ShouldBe(TimeSpan.FromSeconds(2));
        }

        (await identity.RegisterAsync("bia@example.com", Password, CancellationToken.None)).Error.Code.ShouldBe(HashingGate.SaturatedCode);
        (await identity.LoginAsync("nobody@example.com", Password, null, CancellationToken.None)).Error.Code.ShouldBe(HashingGate.SaturatedCode);
        release.Set();
        await busy;

        (await store.GetAsync(id, CancellationToken.None))!.FailedAttempts.ShouldBe(0);
        (await identity.LoginAsync("ana@example.com", Password, null, CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_password_reset_refused_by_the_gate_leaves_the_link_valid_and_the_old_password_in_place()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var outbox = new InMemoryEmailSender();
        using var gate = new HashingGate(new HashingGateSettings(1, 0, TimeSpan.Zero, 2));
        var identity = new IdentityService(
            new InMemoryCustomerStore(), new TokenIssuer(new AuthSettings(new string('k', 48)), clock), clock, emailSender: outbox, passwords: TestHashers.Fast, hashingGate: gate);
        await identity.RegisterConfirmedAsync(outbox, "ana@example.com", Password);
        (await identity.RequestPasswordResetAsync("ana@example.com", CancellationToken.None)).IsSuccess.ShouldBeTrue();
        var token = ConfirmedRegistration.TokenIn(outbox.To("ana@example.com").Last(m => m.Kind == EmailKind.PasswordReset));
        using var release = new ManualResetEventSlim();
        var busy = Hold(gate, release);
        await Until(() => gate.Running == 1);

        var refused = await identity.ResetPasswordAsync(token, "a brand new long password", CancellationToken.None);

        refused.Error.Code.ShouldBe(HashingGate.SaturatedCode);
        refused.Error.RetryAfter.ShouldBe(TimeSpan.FromSeconds(2));
        release.Set();
        await busy;
        (await identity.LoginAsync("ana@example.com", Password, null, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        (await identity.ResetPasswordAsync(token, "a brand new long password", CancellationToken.None)).IsSuccess.ShouldBeTrue();
        (await identity.LoginAsync("ana@example.com", "a brand new long password", null, CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Benchmark_a_burst_of_real_argon2id_hashes_with_and_without_the_gate()
    {
        var parameters = Argon2Parameters.OwaspMinimum;
        var hasher = new PasswordHasher(parameters, TestHashers.Ring);
        var slots = HashingGateSettings.SlotsFor(Environment.ProcessorCount, 64L * 1024 * 1024, parameters);
        const int burst = 24;
        await Task.WhenAll(Enumerable.Range(0, Environment.ProcessorCount).Select(_ => Task.Run(() => hasher.Hash(Password))));

        var unbounded = Stopwatch.StartNew();
        var peakUnbounded = 0;
        var inFlight = 0;
        await Task.WhenAll(Enumerable.Range(0, burst).Select(_ => Task.Run(() =>
        {
            var now = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref peakUnbounded, now);
            hasher.Hash(Password);
            Interlocked.Decrement(ref inFlight);
        })));
        unbounded.Stop();

        using var gate = new HashingGate(new HashingGateSettings(slots, burst, TimeSpan.FromMinutes(1), 1));
        var gated = Stopwatch.StartNew();
        var results = await Task.WhenAll(Enumerable.Range(0, burst).Select(_ => Task.Run(() => gate.RunAsync(() => hasher.Hash(Password), CancellationToken.None))));
        gated.Stop();

        results.ShouldAllBe(r => r.IsSuccess);
        gate.PeakRunning.ShouldBeLessThanOrEqualTo(slots);
        output.WriteLine(
            $"cores={Environment.ProcessorCount} params={parameters} burst={burst} | unbounded: {unbounded.ElapsedMilliseconds} ms, peak in flight {peakUnbounded}, "
            + $"argon2 memory up to {peakUnbounded * parameters.MemoryKiB / 1024} MiB | gated ({slots} slots): {gated.ElapsedMilliseconds} ms, peak in flight {gate.PeakRunning}, "
            + $"argon2 memory up to {gate.PeakRunning * parameters.MemoryKiB / 1024} MiB");
    }

    private static void InterlockedMax(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var seen = Interlocked.CompareExchange(ref target, value, current);
            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }
}
