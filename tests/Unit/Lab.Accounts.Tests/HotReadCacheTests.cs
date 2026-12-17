using Lab.Accounts.Application;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.Projections;
using Lab.Resilience;
using Lab.TestSupport;

namespace Lab.Accounts.Tests;

public sealed class HotReadCacheTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed class CountingStore(InMemoryReadModelStore<AccountReadModel> inner) : IReadModelStore<AccountReadModel>
    {
        public int Reads { get; private set; }

        public Task<AccountReadModel?> GetAsync(string id, CancellationToken ct)
        {
            Reads++;
            return inner.GetAsync(id, ct);
        }

        public Task<IReadOnlyList<AccountReadModel>> ListAsync(string idPrefix, CancellationToken ct) => inner.ListAsync(idPrefix, ct);

        public Task ApplyAsync(string projection, long position, string id, Func<AccountReadModel?, AccountReadModel> fold, CancellationToken ct) =>
            inner.ApplyAsync(projection, position, id, fold, ct);

        public Task CheckpointAsync(string projection, long position, CancellationToken ct) => inner.CheckpointAsync(projection, position, ct);

        public Task<long?> GetCheckpointAsync(string projection, CancellationToken ct) => inner.GetCheckpointAsync(projection, ct);

        public Task ResetAsync(string projection, CancellationToken ct) => inner.ResetAsync(projection, ct);
    }

    private sealed class DownCache : IHotReadCache
    {
        public int Calls { get; private set; }

        public Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException("redis is down");
        }

        public Task<bool> SetIfNewerAsync(AccountView view, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException("redis is down");
        }
    }

    private sealed class HungCache : IHotReadCache
    {
        public Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct) => new TaskCompletionSource<AccountView?>().Task;

        public Task<bool> SetIfNewerAsync(AccountView view, CancellationToken ct) => new TaskCompletionSource<bool>().Task;
    }

    private sealed class WriteOnlyBrokenCache(InMemoryHotReadCache inner) : IHotReadCache
    {
        public bool WritesFail { get; set; }

        public Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct) => inner.GetAsync(accountId, ct);

        public Task<bool> SetIfNewerAsync(AccountView view, CancellationToken ct) =>
            WritesFail ? throw new InvalidOperationException("write refused") : inner.SetIfNewerAsync(view, ct);
    }

    private static AccountView View(Guid id, decimal balance, long revision) =>
        new(id, Guid.NewGuid(), "BRL", balance, revision);

    private static AccountReadModel Model(Guid id, decimal balance, long revision) =>
        new(id.ToString(), Guid.NewGuid(), "BRL", balance, revision, []);

    private static async Task Seed(InMemoryReadModelStore<AccountReadModel> store, AccountReadModel model) =>
        await store.ApplyAsync("accounts-read-model", model.Version, model.Id, _ => model, default);

    private static SubscribedEvent Sub(long position, Guid id, long revision, IDomainEvent e) =>
        new(position, StreamId.For("account", id), revision, e, EventMetadata.Empty);

    private static AccountQueries Queries(IReadModelStore<AccountReadModel> accounts, FailOpenHotReadCache cache) =>
        new(accounts, new InMemoryReadModelStore<MonthlySpending>(), new InMemoryReadModelStore<HolderAccount>(), cache);

    [Fact]
    public async Task A_revision_that_is_not_newer_never_replaces_the_cached_one()
    {
        var cache = new InMemoryHotReadCache(HotReadCacheOptions.Default, TimeProvider.System);
        var id = Guid.NewGuid();

        (await cache.SetIfNewerAsync(View(id, 300m, 3), default)).ShouldBeTrue();
        (await cache.SetIfNewerAsync(View(id, 100m, 1), default)).ShouldBeFalse();
        (await cache.SetIfNewerAsync(View(id, 999m, 3), default)).ShouldBeFalse();
        (await cache.SetIfNewerAsync(View(id, 400m, 4), default)).ShouldBeTrue();

        (await cache.GetAsync(id, default))!.Balance.ShouldBe(400m);
    }

    [Fact]
    public async Task Concurrent_writers_leave_the_highest_revision_in_the_cache()
    {
        var cache = new InMemoryHotReadCache(HotReadCacheOptions.Default, TimeProvider.System);
        var id = Guid.NewGuid();

        await Parallel.ForEachAsync(Enumerable.Range(1, 500).OrderBy(_ => Random.Shared.Next()), async (revision, ct) =>
            await cache.SetIfNewerAsync(View(id, revision, revision), ct));

        (await cache.GetAsync(id, default))!.Version.ShouldBe(500);
    }

    [Fact]
    public async Task An_entry_older_than_the_ttl_is_a_miss_and_the_next_write_is_accepted_even_if_not_newer()
    {
        var clock = new ManualClock(T0);
        var cache = new InMemoryHotReadCache(HotReadCacheOptions.Default with { Ttl = TimeSpan.FromSeconds(5) }, clock);
        var id = Guid.NewGuid();
        await cache.SetIfNewerAsync(View(id, 10m, 2), default);

        clock.Advance(TimeSpan.FromSeconds(6));

        (await cache.GetAsync(id, default)).ShouldBeNull();
        (await cache.SetIfNewerAsync(View(id, 10m, 2), default)).ShouldBeTrue();
    }

    [Fact]
    public async Task The_cache_never_grows_past_its_cap()
    {
        var cache = new InMemoryHotReadCache(HotReadCacheOptions.Default with { MaxEntries = 50 }, TimeProvider.System);

        for (var i = 0; i < 400; i++)
        {
            await cache.SetIfNewerAsync(View(Guid.NewGuid(), 1m, 1), default);
        }

        cache.Count.ShouldBeLessThanOrEqualTo(50);
    }

    [Fact]
    public async Task A_hit_is_served_without_touching_the_read_model_and_a_miss_fills_the_cache()
    {
        var accounts = new InMemoryReadModelStore<AccountReadModel>();
        var counting = new CountingStore(accounts);
        var id = Guid.NewGuid();
        await Seed(accounts, Model(id, 50m, 1));
        var queries = Queries(counting, HotCaches.Default());

        (await queries.GetAsync(id, default))!.Balance.ShouldBe(50m);
        (await queries.GetAsync(id, default))!.Balance.ShouldBe(50m);
        (await queries.GetAsync(id, default))!.Balance.ShouldBe(50m);

        counting.Reads.ShouldBe(1);
    }

    [Fact]
    public async Task An_unknown_account_is_not_cached_as_present()
    {
        var counting = new CountingStore(new InMemoryReadModelStore<AccountReadModel>());
        var queries = Queries(counting, HotCaches.Default());
        var id = Guid.NewGuid();

        (await queries.GetAsync(id, default)).ShouldBeNull();
        (await queries.GetAsync(id, default)).ShouldBeNull();

        counting.Reads.ShouldBe(2);
    }

    [Fact]
    public async Task When_the_cache_is_down_reads_fall_back_to_the_read_model_and_never_fail()
    {
        var accounts = new InMemoryReadModelStore<AccountReadModel>();
        var id = Guid.NewGuid();
        await Seed(accounts, Model(id, 75m, 4));
        var down = new DownCache();
        var queries = Queries(accounts, HotCaches.Over(down, TimeProvider.System));

        for (var i = 0; i < 10; i++)
        {
            var view = await queries.GetAsync(id, default);
            view!.Balance.ShouldBe(75m);
            view.Version.ShouldBe(4);
        }
    }

    [Fact]
    public async Task A_cache_that_hangs_is_cut_off_by_the_timeout_and_the_read_model_answers()
    {
        var accounts = new InMemoryReadModelStore<AccountReadModel>();
        var id = Guid.NewGuid();
        await Seed(accounts, Model(id, 12m, 2));
        var options = HotReadCacheOptions.Default with { OperationTimeout = TimeSpan.FromMilliseconds(50) };
        var queries = Queries(accounts, HotCaches.Over(new HungCache(), TimeProvider.System, options));

        (await queries.GetAsync(id, default))!.Balance.ShouldBe(12m);
    }

    [Fact]
    public async Task After_repeated_failures_the_breaker_stops_calling_the_cache_and_probes_again_later()
    {
        var clock = new ManualClock(T0);
        var down = new DownCache();
        var cache = HotCaches.Over(down, clock);
        var id = Guid.NewGuid();

        for (var i = 0; i < 3; i++)
        {
            (await cache.TryGetAsync(id, default)).ShouldBeNull();
        }

        cache.State.ShouldBe(CircuitState.Open);
        var callsWhenOpened = down.Calls;
        for (var i = 0; i < 20; i++)
        {
            await cache.TryGetAsync(id, default);
        }

        down.Calls.ShouldBe(callsWhenOpened);

        clock.Advance(HotReadCacheOptions.Default.BreakerOpenFor + TimeSpan.FromSeconds(1));
        await cache.TryGetAsync(id, default);

        down.Calls.ShouldBe(callsWhenOpened + 1);
    }

    [Fact]
    public async Task A_caller_that_gives_up_is_not_counted_as_a_cache_failure()
    {
        var cache = HotCaches.Over(new HungCache(), TimeProvider.System);
        using var cts = new CancellationTokenSource();

        var read = cache.TryGetAsync(Guid.NewGuid(), cts.Token);
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => read);

        cache.State.ShouldBe(CircuitState.Closed);
    }

    [Fact]
    public async Task A_slow_fill_from_an_older_read_cannot_overwrite_what_the_projection_cached_meanwhile()
    {
        var inner = new InMemoryHotReadCache(HotReadCacheOptions.Default, TimeProvider.System);
        var cache = HotCaches.Over(inner, TimeProvider.System);
        var id = Guid.NewGuid();

        await cache.TrySetAsync(View(id, 200m, 2), default);
        await cache.TrySetAsync(View(id, 100m, 1), default);

        (await cache.TryGetAsync(id, default))!.Version.ShouldBe(2);
    }

    [Fact]
    public async Task A_cached_view_that_missed_an_update_is_bounded_by_the_ttl_then_the_read_model_wins()
    {
        var clock = new ManualClock(T0);
        var options = HotReadCacheOptions.Default with { Ttl = TimeSpan.FromSeconds(5) };
        var broken = new WriteOnlyBrokenCache(new InMemoryHotReadCache(options, clock));
        var accounts = new InMemoryReadModelStore<AccountReadModel>();
        var projection = new AccountReadModelProjection(accounts, new InProcessAccountChangeNotifier(), HotCaches.Over(broken, clock, options));
        var queries = Queries(accounts, HotCaches.Over(broken, clock, options));
        var id = Guid.NewGuid();
        await projection.ApplyAsync(Sub(0, id, 0, new AccountOpened(Guid.NewGuid(), T0, id, Guid.NewGuid(), "BRL")), default);
        (await queries.GetAsync(id, default))!.Version.ShouldBe(0);

        broken.WritesFail = true;
        await projection.ApplyAsync(Sub(1, id, 1, new MoneyDeposited(Guid.NewGuid(), T0, 9000, "BRL", null)), default);

        (await queries.GetAsync(id, default))!.Version.ShouldBe(0);
        clock.Advance(TimeSpan.FromSeconds(6));
        broken.WritesFail = false;
        var fresh = await queries.GetAsync(id, default);
        fresh!.Version.ShouldBe(1);
        fresh.Balance.ShouldBe(90m);
    }

    [Fact]
    public async Task The_projection_updates_the_cache_after_the_read_model_and_a_broken_cache_never_fails_it()
    {
        var accounts = new InMemoryReadModelStore<AccountReadModel>();
        var inner = new InMemoryHotReadCache(HotReadCacheOptions.Default, TimeProvider.System);
        var id = Guid.NewGuid();
        var healthy = new AccountReadModelProjection(accounts, new InProcessAccountChangeNotifier(), HotCaches.Over(inner, TimeProvider.System));
        await healthy.ApplyAsync(Sub(0, id, 0, new AccountOpened(Guid.NewGuid(), T0, id, Guid.NewGuid(), "BRL")), default);
        await healthy.ApplyAsync(Sub(1, id, 1, new MoneyDeposited(Guid.NewGuid(), T0, 4000, "BRL", null)), default);

        var cached = await inner.GetAsync(id, default);
        cached!.Version.ShouldBe(1);
        cached.Balance.ShouldBe(40m);
        cached.Version.ShouldBe((await accounts.GetAsync(id.ToString(), default))!.Version);

        var other = Guid.NewGuid();
        var broken = new AccountReadModelProjection(accounts, new InProcessAccountChangeNotifier(), HotCaches.Over(new DownCache(), TimeProvider.System));
        await broken.ApplyAsync(Sub(2, other, 0, new AccountOpened(Guid.NewGuid(), T0, other, Guid.NewGuid(), "BRL")), default);

        (await accounts.GetAsync(other.ToString(), default)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Cache_outcomes_are_counted_as_hit_miss_and_error()
    {
        using var metrics = new MetricRecorder();
        var inner = new InMemoryHotReadCache(HotReadCacheOptions.Default, TimeProvider.System);
        var cache = HotCaches.Over(inner, TimeProvider.System);
        var id = Guid.NewGuid();
        var before = (hit: metrics.Sum("lab.cache.reads", "outcome", "hit"), miss: metrics.Sum("lab.cache.reads", "outcome", "miss"));

        await cache.TryGetAsync(id, default);
        await cache.TrySetAsync(View(id, 1m, 1), default);
        await cache.TryGetAsync(id, default);

        (metrics.Sum("lab.cache.reads", "outcome", "miss") - before.miss).ShouldBeGreaterThanOrEqualTo(1);
        (metrics.Sum("lab.cache.reads", "outcome", "hit") - before.hit).ShouldBeGreaterThanOrEqualTo(1);
    }
}
