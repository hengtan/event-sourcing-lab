using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Auth;
using Lab.TestSupport;
using Lab.Web;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Accounts.IntegrationTests;

public sealed class DistributedRateLimitTests
{
    private static readonly AuthSettings Settings = new(new string('s', 48));

    private static WebApplicationFactory<Program> Instance(bool distributed, string redis = RequiresInfraFactAttribute.RedisConnection, int globalPermit = 6, int writePermit = 120) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:SigningKey", Settings.SigningKey);
            b.UseSetting("RateLimit:Global:Permit", globalPermit.ToString(System.Globalization.CultureInfo.InvariantCulture));
            b.UseSetting("RateLimit:Global:WindowSeconds", "3600");
            b.UseSetting("RateLimit:Write:Permit", writePermit.ToString(System.Globalization.CultureInfo.InvariantCulture));
            b.UseSetting("RateLimit:Write:WindowSeconds", "3600");
            b.UseSetting("RateLimit:Distributed:Enabled", distributed ? "true" : "false");
            b.UseSetting("RateLimit:Distributed:Redis", redis);
        });

    private static string Token(string subject) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, LabRoles.Customer, TimeSpan.FromMinutes(5), "default").Value;

    private static Task<HttpResponseMessage> ReadAsync(HttpClient client, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/accounts/{Guid.NewGuid()}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string url, string token, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return client.SendAsync(request);
    }

    private static RedisRateLimitStore Store(TimeProvider clock, string service = "lab.accounts.api") =>
        new(RedisTenantQuotaStore.Connector(RequiresInfraFactAttribute.RedisConnection), service,
            DistributedRateLimitSettings.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()) with { StoreTimeout = TimeSpan.FromSeconds(5) },
            clock, NullLogger<RedisRateLimitStore>.Instance);

    private sealed class SkewedClock(TimeSpan skew) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + skew;
    }

    private static string NewCaller() => $"customer:{Guid.NewGuid():N}";

    [RequiresInfraFact(6379)]
    public async Task Two_instances_sharing_one_redis_enforce_one_global_limit_for_a_caller()
    {
        await using var first = Instance(distributed: true);
        await using var second = Instance(distributed: true);
        using var one = first.CreateClient();
        using var two = second.CreateClient();
        var token = Token(Guid.NewGuid().ToString());

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++)
        {
            statuses.Add((await ReadAsync(i % 2 == 0 ? one : two, token)).StatusCode);
        }

        statuses.ShouldNotContain(HttpStatusCode.TooManyRequests);
        foreach (var client in new[] { one, two })
        {
            var refused = await ReadAsync(client, token);
            refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
            refused.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBeInRange(599, 600);
            var body = await refused.Content.ReadFromJsonAsync<JsonElement>();
            body.GetProperty("title").GetString().ShouldBe(LabRateLimiting.RateLimitedCode);
            body.GetProperty("retryAfterSeconds").GetInt32().ShouldBe((int)refused.Headers.RetryAfter.Delta.Value.TotalSeconds);
        }

        (await ReadAsync(two, Token(Guid.NewGuid().ToString()))).StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Without_the_shared_store_two_instances_let_the_same_caller_through_twice_the_limit()
    {
        await using var first = Instance(distributed: false);
        await using var second = Instance(distributed: false);
        using var one = first.CreateClient();
        using var two = second.CreateClient();
        var token = Token(Guid.NewGuid().ToString());

        var passed = 0;
        for (var i = 0; i < 14; i++)
        {
            passed += (await ReadAsync(i % 2 == 0 ? one : two, token)).StatusCode == HttpStatusCode.TooManyRequests ? 0 : 1;
        }

        passed.ShouldBe(12);
    }

    [RequiresInfraFact(6379)]
    public async Task Concurrent_bursts_from_two_stores_with_skewed_clocks_hand_out_exactly_the_permit()
    {
        var stores = new[] { Store(new SkewedClock(TimeSpan.FromHours(2))), Store(new SkewedClock(TimeSpan.FromHours(-2))) };
        var caller = NewCaller();
        var rules = new[] { new ScopedRule("all", new RateLimitRule(50, TimeSpan.FromHours(1))) };
        var allowed = 0;
        var refused = new List<TimeSpan>();

        await Parallel.ForEachAsync(Enumerable.Range(0, 200), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, ct) =>
        {
            var decision = (await stores[i % 2].TryAcquireAsync(caller, rules, ct)).ShouldNotBeNull();
            if (decision.Allowed)
            {
                Interlocked.Increment(ref allowed);
                return;
            }

            lock (refused)
            {
                refused.Add(decision.RetryAfter);
            }
        });

        allowed.ShouldBe(50);
        refused.Count.ShouldBe(150);
        refused.ShouldAllBe(wait => wait > TimeSpan.FromSeconds(60) && wait <= TimeSpan.FromSeconds(72));
    }

    [RequiresInfraFact(6379)]
    public async Task After_a_burst_the_retry_after_is_the_real_wait_and_one_call_fits_once_it_passes()
    {
        var store = Store(TimeProvider.System);
        var caller = NewCaller();
        var rules = new[] { new ScopedRule("all", new RateLimitRule(5, TimeSpan.FromSeconds(1))) };

        for (var i = 0; i < 5; i++)
        {
            (await store.TryAcquireAsync(caller, rules, default))!.Value.Allowed.ShouldBeTrue();
        }

        var refused = (await store.TryAcquireAsync(caller, rules, default))!.Value;
        refused.Allowed.ShouldBeFalse();
        refused.RetryAfter.ShouldBeInRange(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(200));

        await Task.Delay(refused.RetryAfter + TimeSpan.FromMilliseconds(30));
        (await store.TryAcquireAsync(caller, rules, default))!.Value.Allowed.ShouldBeTrue();
        (await store.TryAcquireAsync(caller, rules, default))!.Value.Allowed.ShouldBeFalse();
    }

    [RequiresInfraFact(6379)]
    public async Task A_call_refused_by_the_write_budget_does_not_spend_the_global_budget()
    {
        var store = Store(TimeProvider.System);
        var caller = NewCaller();
        var global = new ScopedRule("all", new RateLimitRule(10, TimeSpan.FromHours(1)));
        var write = new ScopedRule("write", new RateLimitRule(1, TimeSpan.FromHours(1)));

        (await store.TryAcquireAsync(caller, [global, write], default))!.Value.Allowed.ShouldBeTrue();
        for (var i = 0; i < 5; i++)
        {
            var refused = (await store.TryAcquireAsync(caller, [global, write], default))!.Value;
            refused.Allowed.ShouldBeFalse();
            refused.RetryAfter.ShouldBeGreaterThan(TimeSpan.FromMinutes(59));
        }

        var reads = 0;
        for (var i = 0; i < 12; i++)
        {
            reads += (await store.TryAcquireAsync(caller, [global], default))!.Value.Allowed ? 1 : 0;
        }

        reads.ShouldBe(9);
    }

    [RequiresInfraFact(6379)]
    public async Task The_script_reports_for_every_rule_the_calls_left_and_the_time_until_the_permit_is_back()
    {
        var store = Store(TimeProvider.System);
        var caller = NewCaller();
        var global = new ScopedRule("all", new RateLimitRule(10, TimeSpan.FromHours(1)));
        var write = new ScopedRule("write", new RateLimitRule(2, TimeSpan.FromHours(1)));

        var first = (await store.TryAcquireAsync(caller, [global, write], default))!.Value;
        var second = (await store.TryAcquireAsync(caller, [global, write], default))!.Value;
        var refused = (await store.TryAcquireAsync(caller, [global, write], default))!.Value;

        first.Quotas!.Select(q => (q.Scope, q.Rule, q.Remaining)).ShouldBe([("all", global.Rule, 9L), ("write", write.Rule, 1L)]);
        first.Quotas![0].Reset.ShouldBeInRange(TimeSpan.FromSeconds(359), TimeSpan.FromSeconds(360));
        first.Quotas![1].Reset.ShouldBeInRange(TimeSpan.FromSeconds(1799), TimeSpan.FromSeconds(1800));
        second.Quotas!.Select(q => q.Remaining).ShouldBe([8L, 0L]);
        second.Quotas![1].Reset.ShouldBeInRange(TimeSpan.FromSeconds(3599), TimeSpan.FromSeconds(3600));
        refused.Allowed.ShouldBeFalse();
        refused.Quotas!.Select(q => q.Remaining).ShouldBe([8L, 0L]);
        refused.Quotas![0].Reset.ShouldBeInRange(TimeSpan.FromSeconds(719), TimeSpan.FromSeconds(720));
    }

    [RequiresInfraFact(6379)]
    public async Task Each_service_keeps_its_own_budget_for_the_same_caller_in_the_shared_redis()
    {
        var accounts = Store(TimeProvider.System, "lab.accounts.api");
        var transfers = Store(TimeProvider.System, "lab.transfers.api");
        var caller = NewCaller();
        var rules = new[] { new ScopedRule("all", new RateLimitRule(2, TimeSpan.FromHours(1))) };

        for (var i = 0; i < 2; i++)
        {
            (await accounts.TryAcquireAsync(caller, rules, default))!.Value.Allowed.ShouldBeTrue();
        }

        (await accounts.TryAcquireAsync(caller, rules, default))!.Value.Allowed.ShouldBeFalse();
        (await transfers.TryAcquireAsync(caller, rules, default))!.Value.Allowed.ShouldBeTrue();
        (await Store(TimeProvider.System, "lab.accounts.api").TryAcquireAsync(caller, rules, default))!.Value.Allowed.ShouldBeFalse();
    }

    [Fact]
    public async Task With_redis_unreachable_reads_and_money_writes_fall_back_to_the_local_limit_and_a_new_export_fails_closed()
    {
        using var metrics = new MetricRecorder();
        await using var factory = Instance(distributed: true, redis: "localhost:1", globalPermit: 3);
        using var client = factory.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder.ToString());

        var export = await PostAsync(client, $"/accounts/{Guid.NewGuid()}/statement-exports", token, new { });
        export.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        export.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(1));
        (await export.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().ShouldBe(DistributedRateLimiting.UnavailableCode);

        var open = await PostAsync(client, "/accounts", token, new Lab.Accounts.Contracts.OpenAccountRequest(holder, "BRL"));
        open.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await ReadAsync(client, token)).StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
        (await ReadAsync(client, token)).StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
        var refused = await ReadAsync(client, token);
        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().ShouldBe(LabRateLimiting.RateLimitedCode);

        metrics.Sum("lab.rate_limit.store_unavailable", "mode", "closed").ShouldBeGreaterThanOrEqualTo(1);
        metrics.Sum("lab.rate_limit.store_unavailable", "mode", "local").ShouldBeGreaterThanOrEqualTo(4);
    }
}
