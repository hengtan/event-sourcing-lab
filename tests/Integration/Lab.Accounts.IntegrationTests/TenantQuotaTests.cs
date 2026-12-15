using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Accounts.Contracts;
using Lab.Auth;
using Lab.TestSupport;
using Lab.Web;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Accounts.IntegrationTests;

public sealed class TenantQuotaTests
{
    private static readonly AuthSettings Settings = new(new string('s', 48));

    private static string NewTenant() => $"qa{Guid.NewGuid():N}"[..14];

    private static WebApplicationFactory<Program> Instance(string redis, IReadOnlyDictionary<string, int> quotas, string failMode = "open") =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:SigningKey", Settings.SigningKey);
            b.UseSetting("TenantQuota:Enabled", "true");
            b.UseSetting("TenantQuota:Redis", redis);
            b.UseSetting("TenantQuota:WindowSeconds", "3600");
            b.UseSetting("TenantQuota:WhenStoreUnavailable", failMode);
            foreach (var (tenant, quota) in quotas)
            {
                b.UseSetting($"Tenants:{tenant}:Settings:WriteQuota", quota.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        });

    private static string Token(string subject, string tenant, string role = LabRoles.Customer) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, TimeSpan.FromMinutes(5), tenant).Value;

    private static Task<HttpResponseMessage> Write(HttpClient client, string url, string token, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return client.SendAsync(request);
    }

    private static async Task<Guid> OpenAsync(HttpClient client, Guid holder, string token)
    {
        var response = await Write(client, "/accounts", token, new OpenAccountRequest(holder, "BRL"));
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<AccountResponse>())!.AccountId;
    }

    private static Task<HttpResponseMessage> DepositAsync(HttpClient client, Guid account, string token) =>
        Write(client, $"/accounts/{account}/deposits", token, new MoneyRequest(10m));

    private static async Task ShouldBeTenantQuotaAsync(HttpResponseMessage response, string tenant, int quota)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        var seconds = (int)response.Headers.RetryAfter!.Delta!.Value.TotalSeconds;
        seconds.ShouldBeInRange(1, 3600 / quota);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("title").GetString().ShouldBe(LabTenantQuota.ExceededCode);
        body.GetProperty("tenant").GetString().ShouldBe(tenant);
        body.GetProperty("quota").GetInt32().ShouldBe(quota);
        body.GetProperty("windowSeconds").GetInt32().ShouldBe(3600);
        body.GetProperty("retryAfterSeconds").GetInt32().ShouldBe(seconds);
    }

    [RequiresInfraFact(6379)]
    public async Task Two_instances_draw_from_one_tenant_budget_and_a_tenant_that_exhausts_it_leaves_another_untouched()
    {
        using var metrics = new MetricRecorder();
        var tenantA = NewTenant();
        var tenantB = NewTenant();
        var quotas = new Dictionary<string, int> { [tenantA] = 5, [tenantB] = 5 };
        await using var first = Instance(RequiresInfraFactAttribute.RedisConnection, quotas);
        await using var second = Instance(RequiresInfraFactAttribute.RedisConnection, quotas);
        using var one = first.CreateClient();
        using var two = second.CreateClient();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var aliceToken = Token(alice.ToString(), tenantA);
        var bobToken = Token(bob.ToString(), tenantA);

        var aliceAccount = await OpenAsync(one, alice, aliceToken);
        (await DepositAsync(one, aliceAccount, aliceToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await DepositAsync(one, aliceAccount, aliceToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var bobAccount = await OpenAsync(two, bob, bobToken);
        (await DepositAsync(two, bobAccount, bobToken)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await ShouldBeTenantQuotaAsync(await DepositAsync(two, bobAccount, bobToken), tenantA, 5);
        await ShouldBeTenantQuotaAsync(await DepositAsync(one, aliceAccount, aliceToken), tenantA, 5);
        metrics.Sum("lab.tenant_quota.rejections", "tenant", tenantA).ShouldBe(2);

        var read = new HttpRequestMessage(HttpMethod.Get, $"/accounts/{aliceAccount}");
        read.Headers.Authorization = new AuthenticationHeaderValue("Bearer", aliceToken);
        var balance = await one.SendAsync(read);
        balance.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await balance.Content.ReadFromJsonAsync<AccountResponse>())!.Balance.ShouldBe(20m);
        (await DepositAsync(two, bobAccount, Token("transfers", tenantA, LabRoles.Service))).StatusCode.ShouldBe(HttpStatusCode.OK);

        var carol = Guid.NewGuid();
        var carolToken = Token(carol.ToString(), tenantB);
        var carolAccount = await OpenAsync(one, carol, carolToken);
        (await DepositAsync(one, carolAccount, carolToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var dave = Guid.NewGuid();
        var daveToken = Token(dave.ToString(), tenantB);
        var daveAccount = await OpenAsync(two, dave, daveToken);
        (await DepositAsync(two, daveAccount, daveToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await DepositAsync(two, daveAccount, daveToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ShouldBeTenantQuotaAsync(await DepositAsync(two, daveAccount, daveToken), tenantB, 5);
        metrics.Sum("lab.tenant_quota.rejections", "tenant", tenantB).ShouldBe(1);
    }

    [RequiresInfraFact(6379)]
    public async Task Concurrent_takes_from_two_connections_never_hand_out_more_than_the_quota()
    {
        var settings = TenantQuotaSettings.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()) with { StoreTimeout = TimeSpan.FromSeconds(5) };
        var stores = Enumerable.Range(0, 2)
            .Select(_ => new RedisTenantQuotaStore(RedisTenantQuotaStore.Connector(RequiresInfraFactAttribute.RedisConnection), settings, TimeProvider.System, NullLogger<RedisTenantQuotaStore>.Instance))
            .ToArray();
        var tenant = NewTenant();
        var rule = new QuotaRule(50, TimeSpan.FromHours(1));
        var allowed = 0;
        var refused = new List<TimeSpan>();

        await Parallel.ForEachAsync(Enumerable.Range(0, 200), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, ct) =>
        {
            var decision = (await stores[i % 2].TryTakeAsync(tenant, rule, ct)).ShouldNotBeNull();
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
        refused.ShouldAllBe(wait => wait > TimeSpan.Zero && wait <= TimeSpan.FromSeconds(72));
    }

    [Fact]
    public async Task With_the_store_unreachable_and_fail_open_writes_go_through_and_the_metric_says_so()
    {
        using var metrics = new MetricRecorder();
        var tenant = NewTenant();
        await using var factory = Instance("localhost:1", new Dictionary<string, int> { [tenant] = 1 });
        using var client = factory.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder.ToString(), tenant);

        var account = await OpenAsync(client, holder, token);
        (await DepositAsync(client, account, token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await DepositAsync(client, account, token)).StatusCode.ShouldBe(HttpStatusCode.OK);

        metrics.Sum("lab.tenant_quota.store_unavailable", "mode", "open").ShouldBeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task With_the_store_unreachable_and_fail_closed_a_write_is_a_503_that_did_nothing()
    {
        using var metrics = new MetricRecorder();
        var tenant = NewTenant();
        await using var factory = Instance("localhost:1", new Dictionary<string, int> { [tenant] = 100 }, failMode: "closed");
        using var client = factory.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder.ToString(), tenant);
        var account = await OpenAsync(client, holder, Token("onboarding", tenant, LabRoles.Service));

        var refused = await DepositAsync(client, account, token);

        refused.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        refused.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBe(1);
        var body = await refused.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("title").GetString().ShouldBe(LabTenantQuota.UnavailableCode);
        metrics.Sum("lab.tenant_quota.store_unavailable", "mode", "closed").ShouldBeGreaterThanOrEqualTo(1);
        var read = new HttpRequestMessage(HttpMethod.Get, $"/accounts/{account}");
        read.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        (await (await client.SendAsync(read)).Content.ReadFromJsonAsync<AccountResponse>())!.Balance.ShouldBe(0m);
    }

    [Fact]
    public async Task With_the_store_unreachable_and_fail_local_each_replica_still_holds_the_tenant_to_its_quota()
    {
        using var metrics = new MetricRecorder();
        var tenant = NewTenant();
        await using var factory = Instance("localhost:1", new Dictionary<string, int> { [tenant] = 2 }, failMode: "local");
        using var client = factory.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder.ToString(), tenant);

        var account = await OpenAsync(client, holder, token);
        (await DepositAsync(client, account, token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ShouldBeTenantQuotaAsync(await DepositAsync(client, account, token), tenant, 2);

        metrics.Sum("lab.tenant_quota.store_unavailable", "mode", "local").ShouldBeGreaterThanOrEqualTo(3);
        metrics.Sum("lab.tenant_quota.rejections", "tenant", tenant).ShouldBe(1);
    }
}
