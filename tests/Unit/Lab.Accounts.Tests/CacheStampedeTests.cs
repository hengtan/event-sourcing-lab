using System.Reflection;
using Lab.Accounts.Application;
using Lab.Application;
using Lab.InMemory;
using Lab.Projections;

namespace Lab.Accounts.Tests;

public sealed class CacheStampedeTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private sealed class GatedStore(InMemoryReadModelStore<AccountReadModel> inner) : IReadModelStore<AccountReadModel>
    {
        private int _reads;

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool FailNext { get; set; }

        public int Reads => Volatile.Read(ref _reads);

        public async Task<AccountReadModel?> GetAsync(string id, CancellationToken ct)
        {
            Interlocked.Increment(ref _reads);
            await Gate.Task;
            if (FailNext)
            {
                FailNext = false;
                throw new TimeoutException("mongo timed out");
            }

            return await inner.GetAsync(id, ct);
        }

        public Task<IReadOnlyList<AccountReadModel>> ListAsync(string idPrefix, CancellationToken ct) => inner.ListAsync(idPrefix, ct);

        public Task ApplyAsync(string projection, long position, string id, Func<AccountReadModel?, AccountReadModel> fold, CancellationToken ct) =>
            inner.ApplyAsync(projection, position, id, fold, ct);

        public Task CheckpointAsync(string projection, long position, CancellationToken ct) => inner.CheckpointAsync(projection, position, ct);

        public Task<long?> GetCheckpointAsync(string projection, CancellationToken ct) => inner.GetCheckpointAsync(projection, ct);

        public Task ResetAsync(string projection, CancellationToken ct) => inner.ResetAsync(projection, ct);
    }

    private sealed class CountingCache(InMemoryHotReadCache inner) : IHotReadCache
    {
        private int _lookups;

        public InMemoryHotReadCache Inner => inner;

        public int Lookups => Volatile.Read(ref _lookups);

        public Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct)
        {
            Interlocked.Increment(ref _lookups);
            return inner.GetAsync(accountId, ct);
        }

        public Task<bool> SetIfNewerAsync(AccountView view, CancellationToken ct) => inner.SetIfNewerAsync(view, ct);
    }

    private static CountingCache NewCache() => new(new InMemoryHotReadCache(HotReadCacheOptions.Default, TimeProvider.System));

    private static async Task<InMemoryReadModelStore<AccountReadModel>> Seeded(params AccountReadModel[] models)
    {
        var store = new InMemoryReadModelStore<AccountReadModel>();
        foreach (var m in models)
        {
            await store.ApplyAsync("accounts-read-model", m.Version, m.Id, _ => m, default);
        }

        return store;
    }

    private static AccountReadModel Model(Guid id, decimal balance, long revision, decimal[]? swept = null) =>
        new(id.ToString(), Guid.NewGuid(), "BRL", balance, revision, [], Swept: swept);

    private static Func<AccountQueries> Scopes(IReadModelStore<AccountReadModel> store, FailOpenHotReadCache cache, HotReadFlights flights, IReadModelStore<ShardTotal>? shards = null) =>
        () => new AccountQueries(store, new InMemoryReadModelStore<MonthlySpending>(), new InMemoryReadModelStore<HolderAccount>(), cache, shards, flights);

    private static async Task<List<Task<AccountView?>>> StartConcurrentReadsAsync(Func<AccountQueries> scope, CountingCache cache, Guid id, int count)
    {
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readers = Enumerable.Range(0, count).Select(_ => Task.Run(async () =>
        {
            await go.Task;
            return await scope().GetAsync(id, CancellationToken.None);
        })).ToList();
        go.SetResult();
        while (cache.Lookups < count)
        {
            await Task.Delay(5);
        }

        await Task.Delay(100);
        return readers;
    }

    [Fact]
    public async Task Two_hundred_concurrent_misses_on_one_account_read_the_read_model_once_and_fill_the_cache_once()
    {
        var id = Guid.NewGuid();
        var store = new GatedStore(await Seeded(Model(id, 250m, 7)));
        var cache = NewCache();
        var inner = cache.Inner;
        var scope = Scopes(store, HotCaches.Over(cache, TimeProvider.System), new HotReadFlights());

        var readers = await StartConcurrentReadsAsync(scope, cache, id, 200);
        store.Gate.SetResult();
        var views = await Task.WhenAll(readers);

        store.Reads.ShouldBe(1);
        views.ShouldAllBe(v => v != null && v.Balance == 250m && v.Version == 7);
        (await inner.GetAsync(id, default))!.Version.ShouldBe(7);
        (await scope().GetAsync(id, default))!.Balance.ShouldBe(250m);
        store.Reads.ShouldBe(1);
    }

    [Fact]
    public async Task A_read_model_failure_reaches_every_coalesced_reader_caches_nothing_and_the_next_read_retries()
    {
        var id = Guid.NewGuid();
        var store = new GatedStore(await Seeded(Model(id, 80m, 3))) { FailNext = true };
        var cache = NewCache();
        var inner = cache.Inner;
        var scope = Scopes(store, HotCaches.Over(cache, TimeProvider.System), new HotReadFlights());

        var readers = await StartConcurrentReadsAsync(scope, cache, id, 50);
        store.Gate.SetResult();
        foreach (var reader in readers)
        {
            await Should.ThrowAsync<TimeoutException>(reader);
        }

        store.Reads.ShouldBe(1);
        (await inner.GetAsync(id, default)).ShouldBeNull();

        (await scope().GetAsync(id, default))!.Balance.ShouldBe(80m);
        store.Reads.ShouldBe(2);
    }

    [Fact]
    public async Task A_hot_account_is_coalesced_but_still_never_cached()
    {
        var id = Guid.NewGuid();
        var store = new GatedStore(await Seeded(Model(id, 100m, 4, [0m, 0m])));
        var shards = new InMemoryReadModelStore<ShardTotal>();
        await shards.ApplyAsync("hot-shards", 1, $"{id}.0", _ => new ShardTotal($"{id}.0", id, 0, 30m, 1), default);
        var cache = NewCache();
        var inner = cache.Inner;
        var scope = Scopes(store, HotCaches.Over(cache, TimeProvider.System), new HotReadFlights(), shards);

        var readers = await StartConcurrentReadsAsync(scope, cache, id, 100);
        store.Gate.SetResult();
        var views = await Task.WhenAll(readers);

        views.ShouldAllBe(v => v != null && v.Balance == 130m);
        store.Reads.ShouldBe(1);
        inner.Count.ShouldBe(0);

        await scope().GetAsync(id, default);
        store.Reads.ShouldBe(2);
    }

    [Fact]
    public async Task Different_accounts_load_independently()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var store = new GatedStore(await Seeded(Model(a, 1m, 1), Model(b, 2m, 1)));
        store.Gate.SetResult();
        var scope = Scopes(store, HotCaches.Default(), new HotReadFlights());

        var views = await Task.WhenAll(scope().GetAsync(a, default), scope().GetAsync(b, default));

        views.Select(v => v!.Balance).ShouldBe([1m, 2m]);
        store.Reads.ShouldBe(2);
    }

    [Fact]
    public async Task Writes_into_the_in_memory_cache_expire_spread_around_the_ttl()
    {
        var clock = new ManualClock(T0);
        var options = HotReadCacheOptions.Default with { Ttl = TimeSpan.FromSeconds(10), TtlJitter = 0.2 };
        var cache = new InMemoryHotReadCache(options, clock);
        var ids = Enumerable.Range(0, 2000).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids)
        {
            await cache.SetIfNewerAsync(new AccountView(id, Guid.NewGuid(), "BRL", 1m, 1), default);
        }

        async Task<int> AliveAt(double seconds)
        {
            var alive = 0;
            clock.Advance(T0 + TimeSpan.FromSeconds(seconds) - clock.GetUtcNow());
            foreach (var id in ids)
            {
                if (await cache.GetAsync(id, default) is not null)
                {
                    alive++;
                }
            }

            return alive;
        }

        (await AliveAt(7.99)).ShouldBe(2000);
        var midway = await AliveAt(10);
        midway.ShouldBeInRange(800, 1200);
        (await AliveAt(12)).ShouldBe(0);
    }

    [Fact]
    public void No_debit_handler_can_reach_the_hot_read_cache_or_the_coalesced_reads()
    {
        var forbidden = new[] { typeof(IAccountQueries), typeof(AccountQueries), typeof(FailOpenHotReadCache), typeof(IHotReadCache), typeof(HotReadFlights) };
        var assembly = typeof(AccountQueries).Assembly;
        var handlers = assembly.GetTypes()
            .Where(t => t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICommandHandler<,>)))
            .ToList();

        handlers.Select(h => h.Name).ShouldContain("WithdrawHandler");
        handlers.Select(h => h.Name).ShouldContain("AuthorizeCardPurchaseHandler");
        handlers.Select(h => h.Name).ShouldContain("TransferOutHandler");
        foreach (var handler in handlers)
        {
            DependenciesOf(handler, assembly).ShouldNotContain(t => forbidden.Contains(t), handler.Name);
        }
    }

    private static HashSet<Type> DependenciesOf(Type root, Assembly assembly)
    {
        var seen = new HashSet<Type>();
        var pending = new Stack<Type>([root]);
        while (pending.TryPop(out var type))
        {
            foreach (var parameter in type.GetConstructors().SelectMany(c => c.GetParameters()))
            {
                var dependency = parameter.ParameterType;
                if (seen.Add(dependency) && dependency.Assembly == assembly)
                {
                    pending.Push(dependency);
                }
            }
        }

        return seen;
    }
}
