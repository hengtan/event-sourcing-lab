using System.Net;
using Lab.Bff;
using Lab.Bff.Host;
using Lab.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace Lab.Bff.IntegrationTests;

public sealed class RedisSessionStoreTests
{
    private static ConnectionMultiplexer Connect(string endpoint = RequiresInfraFactAttribute.RedisConnection)
    {
        var options = ConfigurationOptions.Parse(endpoint);
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 1000;
        options.SyncTimeout = 500;
        options.AsyncTimeout = 500;
        return ConnectionMultiplexer.Connect(options);
    }

    private static SessionRecord Record(DateTimeOffset now) =>
        new(SessionService.NewSessionId(), Guid.NewGuid(), "default", "ana@example.com", ["customer"], "access-secret-xyz", now.AddMinutes(5), "refresh-secret-xyz", now, now.AddHours(8), now, 1);

    private static SessionCodec Codec() => new(new SessionCipher(RunningBff.SessionKey));

    [RequiresInfraFact(6379)]
    public async Task What_redis_holds_never_contains_a_raw_token_and_has_a_ttl()
    {
        using var redis = Connect();
        var store = new RedisSessionStore(redis, Codec());
        var record = Record(DateTimeOffset.UtcNow);

        await store.CreateAsync(record, TimeSpan.FromMinutes(15), CancellationToken.None);

        var dump = string.Join('\n', (await redis.GetDatabase().HashGetAllAsync(RedisSessionStore.KeyPrefix + record.Id)).Select(e => $"{e.Name}={e.Value}"));
        dump.ShouldNotContain("access-secret-xyz");
        dump.ShouldNotContain("refresh-secret-xyz");
        dump.ShouldNotContain("ana@example.com");
        var ttl = await redis.GetDatabase().KeyTimeToLiveAsync(RedisSessionStore.KeyPrefix + record.Id);
        ttl.ShouldNotBeNull();
        ttl.Value.ShouldBeLessThanOrEqualTo(TimeSpan.FromMinutes(15));
        ttl.Value.ShouldBeGreaterThan(TimeSpan.FromMinutes(14));
        (await store.GetAsync(record.Id, CancellationToken.None))!.AccessToken.ShouldBe("access-secret-xyz");
        await store.DeleteAsync(record.Id, CancellationToken.None);
        (await store.GetAsync(record.Id, CancellationToken.None)).ShouldBeNull();
    }

    [RequiresInfraFact(6379)]
    public async Task Compare_and_swap_touch_and_ttl_behave_like_the_memory_store()
    {
        using var redis = Connect();
        var store = new RedisSessionStore(redis, Codec());
        var record = Record(DateTimeOffset.UtcNow);
        await store.CreateAsync(record, TimeSpan.FromMinutes(1), CancellationToken.None);

        (await store.ReplaceAsync(record with { AccessToken = "x", Version = 2 }, 9, TimeSpan.FromMinutes(1), CancellationToken.None)).ShouldBeFalse();
        (await store.ReplaceAsync(record with { AccessToken = "renewed", Version = 2 }, 1, TimeSpan.FromMinutes(15), CancellationToken.None)).ShouldBeTrue();
        (await store.GetAsync(record.Id, CancellationToken.None))!.AccessToken.ShouldBe("renewed");
        (await redis.GetDatabase().KeyTimeToLiveAsync(RedisSessionStore.KeyPrefix + record.Id))!.Value.ShouldBeGreaterThan(TimeSpan.FromMinutes(14));

        var seen = DateTimeOffset.UtcNow.AddSeconds(30);
        (await store.TouchAsync(record.Id, seen, TimeSpan.FromMinutes(20), CancellationToken.None)).ShouldBeTrue();
        (await store.GetAsync(record.Id, CancellationToken.None))!.LastSeenAt.ToUnixTimeMilliseconds().ShouldBe(seen.ToUnixTimeMilliseconds());

        await store.DeleteAsync(record.Id, CancellationToken.None);
        (await store.TouchAsync(record.Id, seen, TimeSpan.FromMinutes(20), CancellationToken.None)).ShouldBeFalse();
        (await store.ReplaceAsync(record with { Version = 3 }, 2, TimeSpan.FromMinutes(1), CancellationToken.None)).ShouldBeFalse();
        (await redis.GetDatabase().KeyExistsAsync(RedisSessionStore.KeyPrefix + record.Id)).ShouldBeFalse();
    }

    [RequiresInfraFact(6379)]
    public async Task The_lock_is_exclusive_across_two_connections_and_only_its_owner_releases_it()
    {
        using var redisA = Connect();
        using var redisB = Connect();
        var a = new RedisSessionStore(redisA, Codec());
        var b = new RedisSessionStore(redisB, Codec());
        var id = SessionService.NewSessionId();

        var held = await a.TryLockAsync(id, TimeSpan.FromSeconds(30), CancellationToken.None);
        (await b.TryLockAsync(id, TimeSpan.FromSeconds(30), CancellationToken.None)).ShouldBeNull();
        await held!.DisposeAsync();
        var next = await b.TryLockAsync(id, TimeSpan.FromSeconds(30), CancellationToken.None);
        next.ShouldNotBeNull();
        await held.DisposeAsync();
        (await a.TryLockAsync(id, TimeSpan.FromSeconds(30), CancellationToken.None)).ShouldBeNull();
        await next!.DisposeAsync();
    }

    [RequiresInfraFact(6379)]
    public async Task Two_replicas_sharing_redis_renew_an_expiring_session_exactly_once()
    {
        using var redisA = Connect();
        using var redisB = Connect();
        var clock = TimeProvider.System;
        var settings = new BffSettings(BffSettings.DefaultIdleTimeout, BffSettings.DefaultAbsoluteLifetime, TimeSpan.FromSeconds(30), true, ["http://localhost:5173"], 1024 * 1024, TimeSpan.FromSeconds(30));
        var gateway = new CountingGateway();
        var a = new SessionService(new RedisSessionStore(redisA, Codec()), gateway, settings, clock, NullLogger<SessionService>.Instance);
        var b = new SessionService(new RedisSessionStore(redisB, Codec()), gateway, settings, clock, NullLogger<SessionService>.Instance);
        var login = await a.LoginAsync("ana@example.com", "a long enough password", null, null, null, CancellationToken.None);
        var session = login.Session!;
        gateway.AccessSeconds = 300;

        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => (i % 2 == 0 ? a : b).EnsureFreshAsync(session, null, null, CancellationToken.None))));

        gateway.RefreshCalls.ShouldBe(1);
        results.ShouldAllBe(r => r.IsSuccess && r.Value.AccessToken == "access-2");
        await a.LogoutAsync(results[0].Value, null, CancellationToken.None);
    }

    [Fact]
    public async Task An_unreachable_redis_is_a_session_store_failure_not_a_hang_or_a_silent_miss()
    {
        using var redis = Connect("localhost:6399");
        var store = new RedisSessionStore(redis, Codec());
        var started = System.Diagnostics.Stopwatch.StartNew();

        await Should.ThrowAsync<SessionStoreUnavailableException>(() => store.GetAsync(SessionService.NewSessionId(), CancellationToken.None));
        await Should.ThrowAsync<SessionStoreUnavailableException>(() => store.CreateAsync(Record(DateTimeOffset.UtcNow), TimeSpan.FromMinutes(1), CancellationToken.None));
        await Should.ThrowAsync<SessionStoreUnavailableException>(() => store.DeleteAsync("x", CancellationToken.None));
        await Should.ThrowAsync<SessionStoreUnavailableException>(() => store.TryLockAsync("x", TimeSpan.FromSeconds(1), CancellationToken.None));
        started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task The_whole_service_answers_503_when_redis_is_down_and_calls_no_upstream()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(upstream, new() { ["Redis:ConnectionString"] = "localhost:6399" });
        using var browser = bff.Browser();
        browser.Cookie = $"lab_session={SessionService.NewSessionId()}";

        var me = await browser.SendAsync("GET", "/bff/session");
        var proxied = await browser.SendAsync("GET", "/api/accounts/accounts/abc");
        var login = await browser.LoginAsync();

        me.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        proxied.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        login.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        upstream.To("GET", "/accounts/abc").ShouldBeEmpty();
    }

    [RequiresInfraFact(6379)]
    public async Task A_session_made_on_one_replica_is_served_by_another_through_redis()
    {
        await using var upstream = await FakeUpstream.StartAsync();
        var config = new Dictionary<string, string?> { ["Redis:ConnectionString"] = RequiresInfraFactAttribute.RedisConnection };
        await using var first = await RunningBff.StartAsync(upstream, config);
        await using var second = await RunningBff.StartAsync(upstream, config);
        using var onFirst = first.Browser();
        using var onSecond = second.Browser();
        await onFirst.LoginAsync();
        onSecond.Cookie = onFirst.Cookie;

        var served = await onSecond.SendAsync("GET", "/api/accounts/accounts/abc");
        await onSecond.SendAsync("DELETE", "/bff/session");

        served.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await onFirst.SendAsync("GET", "/bff/session")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private sealed class CountingGateway : IIdentityGateway
    {
        private int _n;
        private int _refreshes;

        public int AccessSeconds { get; set; } = 20;

        public int RefreshCalls => Volatile.Read(ref _refreshes);

        private IdentityTokens Next()
        {
            var n = Interlocked.Increment(ref _n);
            return new IdentityTokens($"access-{n}", AccessSeconds, Guid.NewGuid(), "default", $"refresh-{n}", 3600);
        }

        public Task<LoginOutcome> LoginAsync(string email, string password, string? totpCode, string? clientAddress, CancellationToken ct) => Task.FromResult(LoginOutcome.Granted(Next()));

        public async Task<RefreshOutcome> RefreshAsync(string refreshToken, string? clientAddress, CancellationToken ct)
        {
            Interlocked.Increment(ref _refreshes);
            await Task.Delay(100, ct);
            return RefreshOutcome.Renewed(Next());
        }

        public Task<bool> RevokeAsync(string accessToken, string refreshToken, CancellationToken ct) => Task.FromResult(true);
    }
}
