using System.Diagnostics;
using Lab.Providers.Fx;
using Lab.SharedKernel;

namespace Lab.Providers.Tests;

public class FxQuoteBrokerTests
{
    private static readonly TimeSpan Slowest = TimeSpan.FromMilliseconds(600);

    private static FakeFxProvider Provider(string name, long rateMicros, int latencyMs, FakeFxBehavior behavior = FakeFxBehavior.Answer) =>
        new(name, new Dictionary<string, long> { [FakeFxProvider.Pair("USD", "BRL")] = rateMicros }, TimeSpan.FromMilliseconds(latencyMs), TimeProvider.System, behavior);

    private static async Task Until(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            deadline.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5), "the cancellation never reached the provider");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task Three_providers_asked_together_cost_about_the_slowest_one_not_the_sum()
    {
        var providers = new[] { Provider("alpha", 5_400_000, 200), Provider("bravo", 5_450_000, 400), Provider("charlie", 5_420_000, 600) };
        var broker = new FxQuoteBroker(providers, TimeSpan.FromSeconds(5), TimeProvider.System);

        var watch = Stopwatch.StartNew();
        var result = await broker.QuoteAsync("USD", "BRL", 10_000, CancellationToken.None);
        watch.Stop();

        result.IsSuccess.ShouldBeTrue();
        watch.Elapsed.ShouldBeGreaterThanOrEqualTo(Slowest - TimeSpan.FromMilliseconds(20));
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromMilliseconds(1_000), "200 + 400 + 600 = 1200 ms would mean the calls ran one after another");
        result.Value.Outcomes.ShouldAllBe(o => o.Status == FxProviderStatus.Quoted);
    }

    [Fact]
    public async Task The_same_providers_awaited_one_by_one_cost_the_sum()
    {
        var providers = new[] { Provider("alpha", 5_400_000, 200), Provider("bravo", 5_450_000, 400), Provider("charlie", 5_420_000, 600) };

        var watch = Stopwatch.StartNew();
        foreach (var provider in providers)
        {
            await provider.QuoteAsync("USD", "BRL", CancellationToken.None);
        }

        watch.Stop();

        watch.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(1_180));
    }

    [Fact]
    public async Task The_best_rate_wins_and_the_amount_is_converted_in_minor_units()
    {
        var broker = new FxQuoteBroker(
            [Provider("alpha", 5_400_000, 10), Provider("bravo", 5_432_100, 20), Provider("charlie", 5_420_000, 30)], TimeSpan.FromSeconds(5), TimeProvider.System);

        var result = await broker.QuoteAsync("USD", "BRL", 10_000, CancellationToken.None);

        result.Value.Best.Provider.ShouldBe("bravo");
        result.Value.ConvertedMinor.ShouldBe(54_321);
    }

    [Fact]
    public async Task A_hanging_provider_is_cut_at_its_own_deadline_and_the_others_still_answer()
    {
        var hanging = Provider("charlie", 9_000_000, 0, FakeFxBehavior.Hang);
        var broker = new FxQuoteBroker([Provider("alpha", 5_400_000, 50), Provider("bravo", 5_450_000, 100), hanging], TimeSpan.FromMilliseconds(300), TimeProvider.System);

        var watch = Stopwatch.StartNew();
        var result = await broker.QuoteAsync("USD", "BRL", 10_000, CancellationToken.None);
        watch.Stop();

        result.Value.Best.Provider.ShouldBe("bravo");
        result.Value.Outcomes.Single(o => o.Provider == "charlie").Status.ShouldBe(FxProviderStatus.TimedOut);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
        await Until(() => hanging.Cancelled == 1);
    }

    [Fact]
    public async Task A_failing_provider_and_one_that_does_not_quote_the_pair_leave_the_best_of_the_rest()
    {
        var notQuoting = new FakeFxProvider("delta", new Dictionary<string, long>(), TimeSpan.FromMilliseconds(10), TimeProvider.System);
        var broker = new FxQuoteBroker(
            [Provider("alpha", 5_400_000, 10), Provider("bravo", 9_999_999, 10, FakeFxBehavior.Fail), notQuoting], TimeSpan.FromSeconds(5), TimeProvider.System);

        var result = await broker.QuoteAsync("USD", "BRL", 10_000, CancellationToken.None);

        result.Value.Best.Provider.ShouldBe("alpha");
        result.Value.Outcomes.Single(o => o.Provider == "bravo").Status.ShouldBe(FxProviderStatus.Failed);
        result.Value.Outcomes.Single(o => o.Provider == "delta").Status.ShouldBe(FxProviderStatus.NotQuoted);
    }

    [Fact]
    public async Task When_no_provider_answers_the_quote_is_unavailable_with_a_retry_hint()
    {
        var broker = new FxQuoteBroker(
            [Provider("alpha", 1, 0, FakeFxBehavior.Fail), Provider("bravo", 1, 0, FakeFxBehavior.Hang)], TimeSpan.FromMilliseconds(100), TimeProvider.System);

        var result = await broker.QuoteAsync("USD", "BRL", 10_000, CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe(FxQuoteBroker.NoQuoteCode);
        result.Error.Type.ShouldBe(ErrorType.Unavailable);
        result.Error.RetryAfter.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_caller_that_gives_up_cancels_every_call_still_in_flight()
    {
        var slow = new[] { Provider("alpha", 1, 0, FakeFxBehavior.Hang), Provider("bravo", 1, 0, FakeFxBehavior.Hang) };
        var broker = new FxQuoteBroker(slow, TimeSpan.FromSeconds(30), TimeProvider.System);
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Should.ThrowAsync<OperationCanceledException>(() => broker.QuoteAsync("USD", "BRL", 10_000, caller.Token));

        await Until(() => slow.All(p => p.Cancelled == 1));
    }

    [Theory]
    [InlineData("USD", "USD", 100)]
    [InlineData("XXX", "BRL", 100)]
    [InlineData("USD", "BRL", 0)]
    public async Task Bad_input_is_refused_before_any_provider_is_called(string from, string to, long amount)
    {
        var provider = Provider("alpha", 5_400_000, 0);
        var broker = new FxQuoteBroker([provider], TimeSpan.FromSeconds(1), TimeProvider.System);

        var result = await broker.QuoteAsync(from, to, amount, CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        provider.Calls.ShouldBe(0);
    }

    [Theory]
    [InlineData(10_000, "USD", "BRL", 5_432_100, 54_321)]
    [InlineData(10_000, "USD", "JPY", 151_234_567, 15_123)]
    [InlineData(1_000, "JPY", "USD", 6_612, 661)]
    [InlineData(1, "USD", "BRL", 5_432_100, 5)]
    public void Conversion_respects_each_currency_exponent_and_rounds_toward_zero(long amount, string from, string to, long rate, long expected) =>
        FxRate.Convert(amount, Currency.From(from), Currency.From(to), rate).ShouldBe(expected);

    [Theory]
    [InlineData(long.MaxValue, "USD", "JPY", 200_000_000)]
    [InlineData(long.MaxValue, "USD", "BRL", long.MaxValue)]
    [InlineData(long.MaxValue, "JPY", "BHD", long.MaxValue)]
    public void A_conversion_that_overflows_is_reported_not_wrapped(long amount, string from, string to, long rate) =>
        FxRate.Convert(amount, Currency.From(from), Currency.From(to), rate).ShouldBeNull();

    [Fact]
    public async Task A_provider_that_ignores_its_cancellation_token_is_still_cut_at_the_deadline()
    {
        var deaf = new DelegateProvider("deaf", async (_, _, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None);
            return new FxQuote("deaf", "USD", "BRL", 9_000_000, DateTimeOffset.UtcNow);
        });
        var broker = new FxQuoteBroker([Provider("alpha", 5_400_000, 20), deaf], TimeSpan.FromMilliseconds(200), TimeProvider.System);

        var watch = Stopwatch.StartNew();
        var result = await broker.QuoteAsync("USD", "BRL", 10_000, CancellationToken.None);
        watch.Stop();

        result.Value.Best.Provider.ShouldBe("alpha");
        result.Value.Outcomes.Single(o => o.Provider == "deaf").Status.ShouldBe(FxProviderStatus.TimedOut);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2), "the deadline has to bound the wait even when the provider never looks at its token");
    }

    [Fact]
    public async Task A_provider_that_throws_something_unexpected_is_failed_and_the_quote_still_comes_out()
    {
        var asyncBug = new DelegateProvider("async-bug", async (_, _, _) =>
        {
            await Task.Yield();
            throw new InvalidOperationException("a bug inside the provider");
        });
        var syncBug = new DelegateProvider("sync-bug", (_, _, _) => throw new FormatException("thrown before any await"));
        var broker = new FxQuoteBroker([Provider("alpha", 5_400_000, 10), asyncBug, syncBug], TimeSpan.FromSeconds(5), TimeProvider.System);

        var result = await broker.QuoteAsync("USD", "BRL", 10_000, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Best.Provider.ShouldBe("alpha");
        result.Value.Outcomes.Single(o => o.Provider == "async-bug").Status.ShouldBe(FxProviderStatus.Failed);
        result.Value.Outcomes.Single(o => o.Provider == "sync-bug").Status.ShouldBe(FxProviderStatus.Failed);
    }

    private sealed class DelegateProvider(string name, Func<string, string, CancellationToken, Task<FxQuote>> quote) : IFxQuoteProvider
    {
        public string Name => name;

        public Task<FxQuote> QuoteAsync(string from, string to, CancellationToken ct) => quote(from, to, ct);
    }
}
