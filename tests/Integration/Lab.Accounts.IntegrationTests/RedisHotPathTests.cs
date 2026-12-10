using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Accounts.Infrastructure;
using Lab.Auth;
using Lab.InMemory;
using Lab.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace Lab.Accounts.IntegrationTests;

public sealed class RedisHotPathTests
{
    private static readonly AuthSettings Settings = new(new string('s', 48));

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static ConnectionMultiplexer Connect(string endpoint = RequiresInfraFactAttribute.RedisConnection)
    {
        var options = ConfigurationOptions.Parse(endpoint);
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 1000;
        options.SyncTimeout = 500;
        options.AsyncTimeout = 500;
        return ConnectionMultiplexer.Connect(options);
    }

    private static AccountView View(Guid id, decimal balance, long revision) => new(id, Guid.NewGuid(), "BRL", balance, revision);

    private static AccountChange Change(Guid id, decimal balance, long revision) => new(id, balance, "BRL", revision, DateTimeOffset.UtcNow);

    private static async Task<AccountChange?> NextOrNullAsync(IAccountSubscription subscription, TimeSpan wait)
    {
        using var cts = new CancellationTokenSource(wait);
        try
        {
            await foreach (var change in subscription.ReadAllAsync(cts.Token))
            {
                return change;
            }
        }
        catch (OperationCanceledException)
        {
        }

        return null;
    }

    [RequiresInfraFact(6379)]
    public async Task Two_notifier_instances_sharing_one_redis_deliver_an_event_published_on_one_to_a_watcher_on_the_other()
    {
        using var redisA = Connect();
        using var redisB = Connect();
        var instanceA = new RedisAccountChangeNotifier(redisA, NullLogger<RedisAccountChangeNotifier>.Instance);
        var instanceB = new RedisAccountChangeNotifier(redisB, NullLogger<RedisAccountChangeNotifier>.Instance);
        var account = Guid.NewGuid();
        var unrelated = Guid.NewGuid();
        using var watcherOnB = instanceB.Subscribe(account);
        using var watcherOnA = instanceA.Subscribe(account);
        using var otherAccountOnB = instanceB.Subscribe(unrelated);

        await instanceA.PublishAsync(Change(account, 125m, 7), default);

        var onB = await NextOrNullAsync(watcherOnB, TimeSpan.FromSeconds(5));
        onB.ShouldNotBeNull();
        onB.AccountId.ShouldBe(account);
        onB.Balance.ShouldBe(125m);
        onB.Revision.ShouldBe(7);
        var onA = await NextOrNullAsync(watcherOnA, TimeSpan.FromSeconds(5));
        onA!.Revision.ShouldBe(7);
        (await NextOrNullAsync(watcherOnA, TimeSpan.FromMilliseconds(400))).ShouldBeNull();
        (await NextOrNullAsync(otherAccountOnB, TimeSpan.FromMilliseconds(400))).ShouldBeNull();
    }

    [RequiresInfraFact(6379)]
    public async Task A_watcher_that_leaves_stops_the_redis_subscription_and_a_new_one_still_receives()
    {
        using var redisA = Connect();
        using var redisB = Connect();
        var instanceA = new RedisAccountChangeNotifier(redisA, NullLogger<RedisAccountChangeNotifier>.Instance);
        var instanceB = new RedisAccountChangeNotifier(redisB, NullLogger<RedisAccountChangeNotifier>.Instance);
        var account = Guid.NewGuid();
        var first = instanceB.Subscribe(account);
        first.Dispose();

        using var second = instanceB.Subscribe(account);
        await instanceA.PublishAsync(Change(account, 5m, 1), default);

        (await NextOrNullAsync(second, TimeSpan.FromSeconds(5)))!.Balance.ShouldBe(5m);
    }

    [RequiresInfraFact(6379)]
    public async Task The_redis_cache_never_regresses_a_revision_and_keeps_the_view_intact()
    {
        using var redis = Connect();
        var cache = new RedisHotReadCache(redis, HotReadCacheOptions.Default with { Ttl = TimeSpan.FromSeconds(30) });
        var id = Guid.NewGuid();
        var holder = Guid.NewGuid();
        var view = new AccountView(id, holder, "BRL", 300.55m, 3, "uk");

        (await cache.SetIfNewerAsync(view, default)).ShouldBeTrue();
        (await cache.SetIfNewerAsync(View(id, 100m, 1), default)).ShouldBeFalse();
        (await cache.SetIfNewerAsync(View(id, 999m, 3), default)).ShouldBeFalse();

        (await cache.GetAsync(id, default)).ShouldBe(view);
        (await cache.SetIfNewerAsync(View(id, 400m, 4), default)).ShouldBeTrue();
        (await cache.GetAsync(id, default))!.Version.ShouldBe(4);
    }

    [RequiresInfraFact(6379)]
    public async Task Concurrent_writers_against_redis_leave_the_highest_revision()
    {
        using var redis = Connect();
        var cache = new RedisHotReadCache(redis, HotReadCacheOptions.Default with { Ttl = TimeSpan.FromSeconds(30) });
        var id = Guid.NewGuid();

        await Parallel.ForEachAsync(Enumerable.Range(1, 300).OrderBy(_ => Random.Shared.Next()), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (revision, ct) =>
            await cache.SetIfNewerAsync(View(id, revision, revision), ct));

        (await cache.GetAsync(id, default))!.Version.ShouldBe(300);
    }

    [RequiresInfraFact(6379)]
    public async Task A_redis_entry_expires_after_the_ttl_and_the_next_write_is_accepted()
    {
        using var redis = Connect();
        var cache = new RedisHotReadCache(redis, HotReadCacheOptions.Default with { Ttl = TimeSpan.FromMilliseconds(400) });
        var id = Guid.NewGuid();
        await cache.SetIfNewerAsync(View(id, 10m, 5), default);

        await Task.Delay(900);

        (await cache.GetAsync(id, default)).ShouldBeNull();
        (await cache.SetIfNewerAsync(View(id, 10m, 5), default)).ShouldBeTrue();
    }

    [Fact]
    public async Task With_redis_unreachable_reads_fall_back_to_the_read_model_and_notifications_stay_local()
    {
        using var redis = Connect("localhost:1");
        var options = HotReadCacheOptions.Default with { OperationTimeout = TimeSpan.FromMilliseconds(300) };
        var cache = new FailOpenHotReadCache(new RedisHotReadCache(redis, options), options, TimeProvider.System, NullLogger<FailOpenHotReadCache>.Instance);
        var accounts = new InMemoryReadModelStore<AccountReadModel>();
        var id = Guid.NewGuid();
        await accounts.ApplyAsync("accounts-read-model", 1, id.ToString(), _ => new AccountReadModel(id.ToString(), Guid.NewGuid(), "BRL", 42m, 2, []), default);
        var queries = new AccountQueries(accounts, new InMemoryReadModelStore<MonthlySpending>(), new InMemoryReadModelStore<HolderAccount>(), cache);

        for (var i = 0; i < 5; i++)
        {
            var view = await queries.GetAsync(id, default);
            view!.Balance.ShouldBe(42m);
            view.Version.ShouldBe(2);
        }

        var notifier = new RedisAccountChangeNotifier(redis, NullLogger<RedisAccountChangeNotifier>.Instance);
        using var watcher = notifier.Subscribe(id);
        await notifier.PublishAsync(Change(id, 42m, 2), default);
        (await NextOrNullAsync(watcher, TimeSpan.FromSeconds(3)))!.Revision.ShouldBe(2);
    }

    private static string Token(string subject) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, LabRoles.Customer, TimeSpan.FromMinutes(5), "default").Value;

    private static HttpRequestMessage Authed(HttpMethod method, string url, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        }

        return request;
    }

    [RequiresInfraFact(6379)]
    public async Task The_api_with_redis_configured_caches_the_balance_after_the_projection_and_streams_the_change()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Auth:SigningKey", Settings.SigningKey)
            .UseSetting("Redis:ConnectionString", RequiresInfraFactAttribute.RedisConnection));
        using var client = factory.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder.ToString());
        var opened = await client.SendAsync(Authed(HttpMethod.Post, "/accounts", token, new OpenAccountRequest(holder, "BRL")));
        var account = (await opened.Content.ReadFromJsonAsync<AccountResponse>())!.AccountId;
        using var stream = await SseReader.OpenAsync(client, $"/accounts/{account}/stream", token);

        (await client.SendAsync(Authed(HttpMethod.Post, $"/accounts/{account}/deposits", token, new MoneyRequest(80m)))).EnsureSuccessStatusCode();

        SseMessage message;
        do
        {
            message = await stream.NextAsync();
        }
        while (message.IsComment || JsonSerializer.Deserialize<AccountChangedEvent>(message.Data, Json)!.Balance != 80m);
        using var redis = Connect();
        var key = $"lab:accounts:balance:{account:N}";
        await Eventually.Satisfies(async () => (long?)await redis.GetDatabase().HashGetAsync(key, "rev"), r => r >= 1);
        var read = await client.SendAsync(Authed(HttpMethod.Get, $"/accounts/{account}", token));
        (await read.Content.ReadFromJsonAsync<AccountResponse>())!.Balance.ShouldBe(80m);
    }
}
