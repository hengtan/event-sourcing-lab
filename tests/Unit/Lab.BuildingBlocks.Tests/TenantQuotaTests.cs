using Lab.Tenancy;
using Lab.Web;
using Microsoft.Extensions.Configuration;

namespace Lab.BuildingBlocks.Tests;

public sealed class TenantQuotaTests
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private static readonly QuotaRule FivePerMinute = new(5, TimeSpan.FromSeconds(60));

    private static (int Allowed, BucketState? State, QuotaDecision Last) Drain(BucketState? state, long now, QuotaRule rule, int attempts)
    {
        var allowed = 0;
        QuotaDecision last = default;
        for (var i = 0; i < attempts; i++)
        {
            (var next, last) = TokenBucket.Take(state, now, rule);
            state = next;
            allowed += last.Allowed ? 1 : 0;
        }

        return (allowed, state, last);
    }

    private static IConfiguration Config(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public void A_fresh_bucket_allows_exactly_the_quota_then_refuses_with_the_time_until_the_next_write()
    {
        var (allowed, _, last) = Drain(null, 1_000, FivePerMinute, 8);

        allowed.ShouldBe(5);
        last.Allowed.ShouldBeFalse();
        last.Remaining.ShouldBe(0);
        last.RetryAfter.ShouldBe(TimeSpan.FromSeconds(12));
    }

    [Fact]
    public void Remaining_counts_down_with_each_write()
    {
        var (first, firstDecision) = TokenBucket.Take(null, 0, FivePerMinute);
        var (_, second) = TokenBucket.Take(first, 0, FivePerMinute);

        firstDecision.Remaining.ShouldBe(4);
        second.Remaining.ShouldBe(3);
    }

    [Fact]
    public void The_bucket_refills_in_proportion_to_the_time_passed()
    {
        var (_, empty, _) = Drain(null, 0, FivePerMinute, 5);

        TokenBucket.Take(empty, 11_999, FivePerMinute).Decision.Allowed.ShouldBeFalse();
        var (afterOne, decision) = TokenBucket.Take(empty, 12_000, FivePerMinute);
        decision.Allowed.ShouldBeTrue();
        TokenBucket.Take(afterOne, 12_000, FivePerMinute).Decision.Allowed.ShouldBeFalse();
        Drain(empty, 36_000, FivePerMinute, 10).Allowed.ShouldBe(3);
    }

    [Fact]
    public void A_long_idle_tenant_never_saves_more_than_one_full_quota()
    {
        var (_, empty, _) = Drain(null, 0, FivePerMinute, 5);

        Drain(empty, (long)TimeSpan.FromDays(3).TotalMilliseconds, FivePerMinute, 20).Allowed.ShouldBe(5);
    }

    [Fact]
    public void A_clock_that_goes_back_neither_refills_nor_breaks_the_bucket()
    {
        var (_, empty, _) = Drain(null, 60_000, FivePerMinute, 5);

        var (state, decision) = TokenBucket.Take(empty, 1_000, FivePerMinute);

        decision.Allowed.ShouldBeFalse();
        state.StampMs.ShouldBe(60_000);
        TokenBucket.Take(state, 72_000, FivePerMinute).Decision.Allowed.ShouldBeTrue();
    }

    [Fact]
    public void A_quota_of_one_per_hour_waits_the_whole_hour()
    {
        var rule = new QuotaRule(1, TimeSpan.FromHours(1));
        var (allowed, _, last) = Drain(null, 0, rule, 2);

        allowed.ShouldBe(1);
        last.RetryAfter.ShouldBe(TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task The_in_memory_store_keeps_one_bucket_per_tenant()
    {
        var time = new Clock(DateTimeOffset.UnixEpoch.AddDays(1));
        var store = new InMemoryTenantQuotaStore(time);
        var rule = new QuotaRule(2, TimeSpan.FromSeconds(60));

        (await store.TryTakeAsync("a", rule, default))!.Value.Allowed.ShouldBeTrue();
        (await store.TryTakeAsync("a", rule, default))!.Value.Allowed.ShouldBeTrue();
        (await store.TryTakeAsync("a", rule, default))!.Value.Allowed.ShouldBeFalse();
        (await store.TryTakeAsync("b", rule, default))!.Value.Allowed.ShouldBeTrue();

        time.Advance(TimeSpan.FromSeconds(30));
        (await store.TryTakeAsync("a", rule, default))!.Value.Allowed.ShouldBeTrue();
    }

    [Fact]
    public void The_quota_comes_from_the_tenant_layer_and_falls_back_to_the_platform_baseline()
    {
        var catalog = TenantCatalog.From(Config(new()
        {
            ["Tenants:uk:Settings:Currency"] = "GBP",
            ["Tenants:uk:Settings:WriteQuota"] = "40",
            ["Tenants:us:Settings:Currency"] = "USD",
        }));
        var quota = new TenantQuota(new InMemoryTenantQuotaStore(TimeProvider.System), catalog, TenantQuotaSettings.From(Config(new() { ["TenantQuota:Enabled"] = "true" })));

        quota.RuleFor("uk").ShouldBe(new QuotaRule(40, TimeSpan.FromSeconds(60)));
        quota.RuleFor("us").Permit.ShouldBe(TenantQuotaSettings.SafeDefaultWriteQuota);
        quota.RuleFor("nowhere").Permit.ShouldBe(TenantQuotaSettings.SafeDefaultWriteQuota);
        var raised = new TenantQuota(new InMemoryTenantQuotaStore(TimeProvider.System), catalog, TenantQuotaSettings.From(Config(new() { ["TenantQuota:DefaultWriteQuota"] = "900" })));
        raised.RuleFor("us").Permit.ShouldBe(900);
        raised.RuleFor("uk").Permit.ShouldBe(40);
        quota.MetricTag("UK").ShouldBe("uk");
        quota.MetricTag("nowhere").ShouldBe("other");
    }

    [Fact]
    public async Task Tenant_ids_differing_only_in_case_share_one_bucket()
    {
        var catalog = TenantCatalog.From(Config(new() { ["Tenants:uk:Settings:WriteQuota"] = "1" }));
        var quota = new TenantQuota(new InMemoryTenantQuotaStore(TimeProvider.System), catalog, TenantQuotaSettings.From(Config(new() { ["TenantQuota:Enabled"] = "true" })));

        (await quota.TakeAsync("uk", default)).Outcome.ShouldBe(QuotaOutcome.Allowed);
        var refused = await quota.TakeAsync("UK", default);
        refused.Outcome.ShouldBe(QuotaOutcome.Exceeded);
        refused.Tenant.ShouldBe("uk");
        refused.RetryAfter.ShouldBeInRange(TimeSpan.FromSeconds(59), TimeSpan.FromSeconds(60));
    }

    [Fact]
    public void Settings_default_to_off_one_minute_and_fail_open()
    {
        var settings = TenantQuotaSettings.From(Config([]));

        settings.Enabled.ShouldBeFalse();
        settings.Window.ShouldBe(TimeSpan.FromSeconds(60));
        settings.WhenStoreUnavailable.ShouldBe(QuotaStoreFailMode.Open);
        settings.DefaultWriteQuota.ShouldBe(3000);
        settings.RedisConnection.ShouldBeNull();
        TenantQuotaSettings.From(Config(new() { ["Redis:ConnectionString"] = "cache:6379" })).RedisConnection.ShouldBe("cache:6379");
        TenantQuotaSettings.From(Config(new() { ["Redis:ConnectionString"] = "cache:6379", ["TenantQuota:Redis"] = "quota:6379" })).RedisConnection.ShouldBe("quota:6379");
        TenantQuotaSettings.From(Config(new() { ["TenantQuota:WhenStoreUnavailable"] = "Closed" })).WhenStoreUnavailable.ShouldBe(QuotaStoreFailMode.Closed);
    }

    [Fact]
    public void Invalid_settings_stop_the_service_from_starting()
    {
        Should.Throw<InvalidOperationException>(() => TenantQuotaSettings.From(Config(new() { ["TenantQuota:WindowSeconds"] = "0" })));
        Should.Throw<InvalidOperationException>(() => TenantQuotaSettings.From(Config(new() { ["TenantQuota:WindowSeconds"] = "3601" })));
        Should.Throw<InvalidOperationException>(() => TenantQuotaSettings.From(Config(new() { ["TenantQuota:WhenStoreUnavailable"] = "maybe" })));
        Should.Throw<InvalidOperationException>(() => TenantQuotaSettings.From(Config(new() { ["TenantQuota:DefaultWriteQuota"] = "0" })));
        Should.Throw<InvalidOperationException>(() => TenantQuotaSettings.Validate(TenantCatalog.From(Config(new() { ["Tenants:uk:Settings:WriteQuota"] = "0" }))));
        Should.NotThrow(() => TenantQuotaSettings.Validate(TenantCatalog.Demo()));
    }

    private sealed class DownStore : ITenantQuotaStore
    {
        public Task<QuotaDecision?> TryTakeAsync(string tenant, QuotaRule rule, CancellationToken ct) => Task.FromResult<QuotaDecision?>(null);
    }

    [Fact]
    public async Task In_local_mode_a_store_that_cannot_answer_hands_the_decision_to_a_per_replica_bucket()
    {
        var catalog = TenantCatalog.From(Config(new() { ["Tenants:uk:Settings:WriteQuota"] = "2" }));
        var settings = TenantQuotaSettings.From(Config(new() { ["TenantQuota:WhenStoreUnavailable"] = "local" }));
        var quota = new TenantQuota(new DownStore(), catalog, settings, new InMemoryTenantQuotaStore(TimeProvider.System));

        settings.WhenStoreUnavailable.ShouldBe(QuotaStoreFailMode.Local);
        (await quota.TakeAsync("uk", default)).ShouldSatisfyAllConditions(r => r.Outcome.ShouldBe(QuotaOutcome.Allowed), r => r.DecidedLocally.ShouldBeTrue());
        (await quota.TakeAsync("uk", default)).Outcome.ShouldBe(QuotaOutcome.Allowed);
        var refused = await quota.TakeAsync("uk", default);
        refused.Outcome.ShouldBe(QuotaOutcome.Exceeded);
        refused.DecidedLocally.ShouldBeTrue();
        refused.RetryAfter.ShouldBeInRange(TimeSpan.FromSeconds(29), TimeSpan.FromSeconds(30));
        (await new TenantQuota(new DownStore(), catalog, settings).TakeAsync("uk", default)).Outcome.ShouldBe(QuotaOutcome.StoreUnavailable);
    }
}
