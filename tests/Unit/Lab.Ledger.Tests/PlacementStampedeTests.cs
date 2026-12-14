using Lab.Ledger.Infrastructure;
using Lab.Tenancy;
using Microsoft.Extensions.Configuration;

namespace Lab.Ledger.Tests;

public sealed class PlacementStampedeTests
{
    private const string Pg = "Host=localhost;Username=lab;Password=lab;Database=";

    private sealed class GatedDirectory : ITenantPlacementDirectory
    {
        private int _finds;

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Fail { get; set; }

        public int Finds => Volatile.Read(ref _finds);

        public async Task<TenantPlacement?> FindAsync(string tenant, CancellationToken ct)
        {
            Interlocked.Increment(ref _finds);
            await Gate.Task;
            return Fail ? throw new TimeoutException("control database timed out") : null;
        }

        public Task<IReadOnlyList<TenantPlacement>> AllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TenantPlacement>>([]);

        public Task<bool> BeginMoveAsync(string tenant, string from, string to, CancellationToken ct) => Task.FromResult(false);

        public Task<bool> CompleteMoveAsync(string tenant, string from, string to, CancellationToken ct) => Task.FromResult(false);

        public Task AbortMoveAsync(string tenant, string from, CancellationToken ct) => Task.CompletedTask;
    }

    private static LedgerCellTopology Topology(params (string Key, string Value)[] more)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new (string Key, string Value)[]
        {
            ("Postgres:ConnectionString", Pg + "control"),
            ("Ledger:Cells:shared:ConnectionString", Pg + "cell_shared"),
            ("Ledger:Cells:whale-1:ConnectionString", Pg + "cell_whale"),
            ("Tenants:uk:Settings:Currency", "GBP"),
            ("Tenants:whale:Settings:Currency", "GBP"),
            ("Tenants:whale:Settings:Cell", "whale-1"),
        }.Concat(more).ToDictionary(p => p.Key, p => (string?)p.Value)).Build();
        return LedgerCellTopology.Read(configuration, TenantCatalog.From(configuration))!;
    }

    [Fact]
    public async Task Concurrent_misses_for_one_tenant_share_one_directory_read_and_other_tenants_load_on_their_own()
    {
        var directory = new GatedDirectory();
        var placements = new TenantPlacements(directory, Topology(), TimeProvider.System);

        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolves = Enumerable.Range(0, 200)
            .Select(i => Task.Run(async () =>
            {
                await go.Task;
                return await placements.ResolveAsync(i % 2 == 0 ? "uk" : "UK", CancellationToken.None);
            }))
            .Append(Task.Run(async () =>
            {
                await go.Task;
                return await placements.ResolveAsync("whale", CancellationToken.None);
            }))
            .ToList();
        go.SetResult();
        while (directory.Finds < 2)
        {
            await Task.Delay(5);
        }

        await Task.Delay(100);
        directory.Gate.SetResult();
        var resolved = await Task.WhenAll(resolves);

        directory.Finds.ShouldBe(2);
        resolved.Take(200).ShouldAllBe(p => p != null && p.Cell == "shared");
        resolved[^1]!.Cell.ShouldBe("whale-1");
    }

    [Fact]
    public async Task A_failed_first_lookup_reaches_every_waiter_and_the_next_call_asks_again()
    {
        var directory = new GatedDirectory { Fail = true };
        var placements = new TenantPlacements(directory, Topology(), TimeProvider.System);

        var waiters = Enumerable.Range(0, 20).Select(_ => placements.ResolveAsync("uk", CancellationToken.None)).ToList();
        directory.Gate.SetResult();
        foreach (var waiter in waiters)
        {
            await Should.ThrowAsync<TimeoutException>(waiter);
        }

        directory.Finds.ShouldBe(1);
        directory.Fail = false;
        (await placements.ResolveAsync("uk", CancellationToken.None))!.Cell.ShouldBe("shared");
        directory.Finds.ShouldBe(2);
    }

    [Fact]
    public void The_placement_cache_jitter_is_configurable_and_refuses_a_value_outside_zero_to_one()
    {
        Topology().PlacementCacheJitter.ShouldBe(0.2);
        Topology(("Ledger:Placement:CacheJitter", "0.1")).PlacementCacheJitter.ShouldBe(0.1);
        Should.Throw<InvalidOperationException>(() => Topology(("Ledger:Placement:CacheJitter", "1")))
            .Message.ShouldContain("Ledger:Placement:CacheJitter");
    }
}
