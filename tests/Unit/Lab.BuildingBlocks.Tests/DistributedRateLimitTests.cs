using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.TestSupport;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lab.BuildingBlocks.Tests;

public sealed class DistributedRateLimitTests
{
    private static readonly RateLimitRule FivePerMinute = new(5, TimeSpan.FromSeconds(60));
    private const long Second = 1_000_000;

    private static (int Allowed, long? Tat, LimitDecision Last) Hammer(long? tat, long now, RateLimitRule rule, int attempts)
    {
        var allowed = 0;
        LimitDecision last = default;
        for (var i = 0; i < attempts; i++)
        {
            (var next, last) = Gcra.Take(tat, now, rule);
            tat = next;
            allowed += last.Allowed ? 1 : 0;
        }

        return (allowed, tat, last);
    }

    private static IConfiguration Config(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public void A_fresh_caller_may_burst_exactly_the_permit_and_then_waits_one_emission_interval()
    {
        var (allowed, _, last) = Hammer(null, 10 * Second, FivePerMinute, 9);

        allowed.ShouldBe(5);
        last.Allowed.ShouldBeFalse();
        last.RetryAfter.ShouldBe(TimeSpan.FromSeconds(12));
    }

    [Fact]
    public void The_retry_after_shrinks_as_time_passes_and_one_call_fits_exactly_when_it_reaches_zero()
    {
        var (_, tat, _) = Hammer(null, 0, FivePerMinute, 5);

        Gcra.Take(tat, 7 * Second, FivePerMinute).Decision.RetryAfter.ShouldBe(TimeSpan.FromSeconds(5));
        Gcra.Take(tat, 12 * Second - 1, FivePerMinute).Decision.Allowed.ShouldBeFalse();
        var (after, decision) = Gcra.Take(tat, 12 * Second, FivePerMinute);
        decision.Allowed.ShouldBeTrue();
        Gcra.Take(after, 12 * Second, FivePerMinute).Decision.Allowed.ShouldBeFalse();
    }

    [Fact]
    public void A_refused_call_leaves_the_state_untouched_so_hammering_does_not_push_the_wait_further()
    {
        var (_, tat, _) = Hammer(null, 0, FivePerMinute, 5);

        var (after, refused) = Gcra.Take(tat, Second, FivePerMinute);

        refused.Allowed.ShouldBeFalse();
        after.ShouldBe(tat!.Value);
        Hammer(after, Second, FivePerMinute, 1000).Tat.ShouldBe(tat.Value);
    }

    [Fact]
    public void A_long_idle_caller_never_saves_more_than_one_permit()
    {
        var (_, tat, _) = Hammer(null, 0, FivePerMinute, 5);

        Hammer(tat, (long)TimeSpan.FromDays(3).TotalMicroseconds, FivePerMinute, 50).Allowed.ShouldBe(5);
    }

    [Fact]
    public void A_clock_that_goes_back_does_not_refill_the_budget()
    {
        var (_, tat, _) = Hammer(null, 3600 * Second, FivePerMinute, 5);

        Hammer(tat, 0, FivePerMinute, 10).Allowed.ShouldBe(0);
        Hammer(tat, 3600 * Second, FivePerMinute, 10).Allowed.ShouldBe(0);
    }

    [Fact]
    public void Under_constant_pressure_any_window_admits_at_most_twice_the_permit_and_the_long_run_rate_is_the_permit()
    {
        var rule = new RateLimitRule(5, TimeSpan.FromSeconds(1));
        long? tat = null;
        var admitted = new List<long>();
        for (long now = 0; now < 20 * Second; now += 1000)
        {
            (tat, var decision) = Gcra.Take(tat, now, rule);
            if (decision.Allowed)
            {
                admitted.Add(now);
            }
        }

        admitted.Count.ShouldBeInRange(100, 105);
        var worst = admitted.Select((start, i) => admitted.Skip(i).TakeWhile(t => t < start + Second).Count()).Max();
        worst.ShouldBeLessThanOrEqualTo(2 * rule.Permit);
    }

    [Fact]
    public void An_interval_that_does_not_divide_evenly_still_bursts_exactly_the_permit()
    {
        var rule = new RateLimitRule(7, TimeSpan.FromSeconds(1));

        Gcra.IntervalMicros(rule).ShouldBe(142_857);
        Hammer(null, 0, rule, 20).Allowed.ShouldBe(7);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(200, 1)]
    [InlineData(1000, 1)]
    [InlineData(1001, 2)]
    [InlineData(599_999, 600)]
    public void Retry_after_rounds_up_to_whole_seconds_and_is_never_below_one(int milliseconds, int seconds) =>
        LabRateLimiting.RetryAfterSeconds(TimeSpan.FromMilliseconds(milliseconds)).ShouldBe(seconds);

    [Fact]
    public void The_distributed_limit_is_off_unless_configured_and_falls_back_to_the_local_limit_by_default()
    {
        var settings = DistributedRateLimitSettings.From(Config([]));

        settings.Enabled.ShouldBeFalse();
        settings.WhenStoreUnavailable.ShouldBe(LimitStoreFailMode.Local);
        settings.StoreTimeout.ShouldBe(TimeSpan.FromMilliseconds(250));
        DistributedRateLimitSettings.From(Config(new() { ["RateLimit:Distributed:Enabled"] = "true", ["Redis:ConnectionString"] = "redis:6379" }))
            .RedisConnection.ShouldBe("redis:6379");
    }

    [Fact]
    public void Turning_it_on_without_a_redis_or_with_an_unknown_mode_stops_the_service_from_starting()
    {
        Should.Throw<InvalidOperationException>(() => DistributedRateLimitSettings.From(Config(new() { ["RateLimit:Distributed:Enabled"] = "true" })));
        Should.Throw<InvalidOperationException>(() => DistributedRateLimitSettings.From(Config(new() { ["RateLimit:Distributed:WhenStoreUnavailable"] = "maybe" })));
    }

    [Fact]
    public void Keys_of_one_caller_share_a_cluster_hash_slot_and_each_service_keeps_its_own()
    {
        RedisRateLimitStore.Key("lab.accounts.api", "customer:abc", "all").ShouldBe("lab:rl:lab.accounts.api:{customer:abc}:all");
        RedisRateLimitStore.Key("lab.accounts.api", "customer:abc", "write").ShouldBe("lab:rl:lab.accounts.api:{customer:abc}:write");
        RedisRateLimitStore.Key("lab.transfers.api", "customer:abc", "all").ShouldNotBe(RedisRateLimitStore.Key("lab.accounts.api", "customer:abc", "all"));
    }

    private sealed class ScriptedStore : IRateLimitStore
    {
        public Func<IReadOnlyList<ScopedRule>, LimitDecision?> Answer { get; set; } = _ => new LimitDecision(true, TimeSpan.Zero);

        public List<IReadOnlyList<ScopedRule>> Calls { get; } = [];

        public Task<LimitDecision?> TryAcquireAsync(string caller, IReadOnlyList<ScopedRule> rules, CancellationToken ct)
        {
            lock (Calls)
            {
                Calls.Add(rules);
            }

            return Task.FromResult(Answer(rules));
        }
    }

    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(ScriptedStore store, string defaultMode = "local")
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["RateLimit:Global:Permit"] = "3";
        builder.Configuration["RateLimit:Global:WindowSeconds"] = "3600";
        builder.Configuration["RateLimit:Write:Permit"] = "2";
        builder.Configuration["RateLimit:Write:WindowSeconds"] = "3600";
        builder.Configuration["RateLimit:Distributed:Enabled"] = "true";
        builder.Configuration["RateLimit:Distributed:Redis"] = "localhost:1";
        builder.Configuration["RateLimit:Distributed:WhenStoreUnavailable"] = defaultMode;
        builder.Services.AddProblemDetails();
        builder.Services.AddLabRateLimiting(builder.Configuration);
        builder.Services.AddSingleton<IRateLimitStore>(store);
        var app = builder.Build();
        LabRateLimiting.UseLabRateLimiting(app);
        app.MapGet("/read", () => "ok");
        app.MapGet("/open", () => "ok").WhenLimitStoreUnavailable(LimitStoreFailMode.Open);
        app.MapPost("/write", () => "ok").RequiresIdempotencyKey();
        app.MapPost("/export", () => "ok").RequiresIdempotencyKey().WhenLimitStoreUnavailable(LimitStoreFailMode.Closed);
        app.MapGet("/health", () => "ok");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return (app, new HttpClient { BaseAddress = new Uri(address) });
    }

    private static Uri At(string path) => new(path, UriKind.Relative);

    [Fact]
    public async Task A_write_asks_the_shared_store_for_the_global_and_the_write_budget_in_one_call_and_a_read_only_for_the_global()
    {
        var store = new ScriptedStore();
        var (app, client) = await StartAsync(store);
        await using var _ = app;

        (await client.GetAsync(At("/read"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PostAsync(At("/write"), null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync(At("/health"))).StatusCode.ShouldBe(HttpStatusCode.OK);

        store.Calls.Count.ShouldBe(2);
        store.Calls[0].Select(r => r.Scope).ShouldBe(["all"]);
        store.Calls[1].Select(r => r.Scope).ShouldBe(["all", "write"]);
        store.Calls[1][1].Rule.ShouldBe(new RateLimitRule(2, TimeSpan.FromHours(1)));
    }

    [Fact]
    public async Task A_refusal_from_the_shared_store_is_a_429_whose_retry_after_rounds_the_wait_up()
    {
        using var metrics = new MetricRecorder();
        var store = new ScriptedStore { Answer = _ => new LimitDecision(false, TimeSpan.FromMilliseconds(4_200)) };
        var (app, client) = await StartAsync(store);
        await using var _ = app;

        var refused = await client.GetAsync(At("/read"));

        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        refused.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(5));
        var body = await refused.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("title").GetString().ShouldBe(LabRateLimiting.RateLimitedCode);
        body.GetProperty("retryAfterSeconds").GetInt32().ShouldBe(5);
        metrics.Sum("lab.rate_limit.rejections", "store", "redis").ShouldBe(1);
    }

    [Fact]
    public async Task With_the_store_down_a_local_route_falls_back_to_the_per_replica_limit()
    {
        using var metrics = new MetricRecorder();
        var (app, client) = await StartAsync(new ScriptedStore { Answer = _ => null });
        await using var _ = app;

        for (var i = 0; i < 3; i++)
        {
            (await client.GetAsync(At("/read"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var refused = await client.GetAsync(At("/read"));

        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        refused.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBeGreaterThanOrEqualTo(1);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().ShouldBe(LabRateLimiting.RateLimitedCode);
        metrics.Sum("lab.rate_limit.store_unavailable", "mode", "local").ShouldBe(4);
        metrics.Sum("lab.rate_limit.rejections", "store", "local").ShouldBe(1);
    }

    [Fact]
    public async Task With_the_store_down_an_open_route_goes_through_with_no_limit_at_all()
    {
        using var metrics = new MetricRecorder();
        var (app, client) = await StartAsync(new ScriptedStore { Answer = _ => null });
        await using var _ = app;

        for (var i = 0; i < 10; i++)
        {
            (await client.GetAsync(At("/open"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        metrics.Sum("lab.rate_limit.store_unavailable", "mode", "open").ShouldBe(10);
    }

    [Fact]
    public async Task With_the_store_down_a_closed_route_is_a_503_that_did_nothing_while_a_local_write_still_runs()
    {
        using var metrics = new MetricRecorder();
        var (app, client) = await StartAsync(new ScriptedStore { Answer = _ => null });
        await using var _ = app;

        var refused = await client.PostAsync(At("/export"), null);

        refused.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        refused.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(1));
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().ShouldBe(DistributedRateLimiting.UnavailableCode);
        (await client.PostAsync(At("/write"), null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        metrics.Sum("lab.rate_limit.store_unavailable", "mode", "closed").ShouldBe(1);
    }

    [Fact]
    public async Task The_service_wide_default_mode_applies_to_routes_that_name_none()
    {
        var (app, client) = await StartAsync(new ScriptedStore { Answer = _ => null }, defaultMode: "closed");
        await using var _ = app;

        (await client.GetAsync(At("/read"))).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await client.GetAsync(At("/open"))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}
