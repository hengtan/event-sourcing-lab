using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.Tenancy;

namespace Lab.Ledger.Tests;

public sealed class TenantShardRouterTests
{
    private static readonly ConsistentHashRing Ring = new(["s1", "s2"]);

    private sealed class Shards
    {
        public Dictionary<string, InMemoryJournalStore> Stores { get; } = new()
        {
            ["s1"] = new(), ["s2"] = new(), ["whale-1"] = new(),
        };

        public InMemoryTenantShardDirectory Directory { get; } = new();

        public TenantShardRouter Router { get; }

        public CellRoutedJournalStore Book { get; }

        public Shards()
        {
            Router = new TenantShardRouter(Ring, Directory, Stores.Keys);
            Book = new CellRoutedJournalStore(
                Router,
                Stores.ToDictionary(s => s.Key, s => (IJournalStore)s.Value),
                Stores.Keys.ToDictionary(k => k, _ => 4));
        }
    }

    private static Journal Fund(string tenant, long amount, string reference) =>
        Journal.Create(reference, tenant, "GBP", "fund", DateTimeOffset.UnixEpoch, [
            new Posting(AccountCode.Clearing(tenant, "GBP"), -amount),
            new Posting(AccountCode.Wallet(tenant, Guid.Parse("00000000-0000-0000-0000-000000000001"), "GBP"), amount),
        ]).Value;

    private static string TenantOn(string shard) => Enumerable.Range(0, 1000).Select(i => $"t{i}").First(t => Ring.ShardFor(t) == shard);

    [Fact]
    public async Task A_tenant_without_an_override_writes_and_reads_on_the_shard_the_ring_gives()
    {
        var shards = new Shards();
        var tenant = TenantOn("s2");

        (await shards.Book.PostAsync(Fund(tenant, 500, "f1"), default)).IsSuccess.ShouldBeTrue();

        (await shards.Stores["s2"].BalancesAsync(tenant, default)).Values.Sum().ShouldBe(0);
        (await shards.Stores["s2"].BalancesAsync(tenant, default)).Count.ShouldBe(2);
        (await shards.Stores["s1"].BalancesAsync(tenant, default)).ShouldBeEmpty();
        (await shards.Book.BalanceAsync(AccountCode.Clearing(tenant, "GBP"), default)).ShouldBe(-500);
    }

    [Fact]
    public async Task An_override_puts_a_whale_on_its_dedicated_shard_outside_the_ring()
    {
        var shards = new Shards();
        var whale = TenantOn("s1");
        (await shards.Directory.CompareAndSetAsync(whale, 0, "whale-1", ShardEntryState.Active, null, "pin", default)).ShouldNotBeNull();

        (await shards.Book.PostAsync(Fund(whale, 700, "f1"), default)).IsSuccess.ShouldBeTrue();

        (await shards.Stores["whale-1"].BalancesAsync(whale, default)).Count.ShouldBe(2);
        (await shards.Stores["s1"].BalancesAsync(whale, default)).ShouldBeEmpty();
        Ring.Shards.ShouldNotContain("whale-1");
    }

    [Fact]
    public async Task While_copying_the_tenant_keeps_writing_on_its_source_and_once_frozen_its_writes_are_refused()
    {
        var shards = new Shards();
        var tenant = TenantOn("s1");
        var copying = await shards.Directory.CompareAndSetAsync(tenant, 0, "s1", ShardEntryState.Copying, "s2", "copying", default);

        (await shards.Book.PostAsync(Fund(tenant, 100, "f1"), default)).IsSuccess.ShouldBeTrue();
        (await shards.Stores["s1"].BalancesAsync(tenant, default)).Count.ShouldBe(2);

        await shards.Directory.CompareAndSetAsync(tenant, copying!.Version, "s1", ShardEntryState.Frozen, "s2", "frozen", default);
        var refused = await shards.Book.PostAsync(Fund(tenant, 100, "f2"), default);

        refused.Error.Code.ShouldBe(CellErrors.MigratingCode);
        (await shards.Book.BalanceAsync(AccountCode.Clearing(tenant, "GBP"), default)).ShouldBe(-100);
    }

    [Fact]
    public async Task A_directory_change_from_a_stale_version_is_refused()
    {
        var directory = new InMemoryTenantShardDirectory();
        var first = await directory.CompareAndSetAsync("acme", 0, "s1", ShardEntryState.Copying, "s2", "copying", default);

        (await directory.CompareAndSetAsync("acme", 0, "s1", ShardEntryState.Active, null, "pin", default)).ShouldBeNull();
        (await directory.CompareAndSetAsync("acme", first!.Version, "s2", ShardEntryState.Active, null, "switched", default))!.Version.ShouldBe(2);
        (await directory.CompareAndSetAsync("acme", first.Version, "s1", ShardEntryState.Active, null, "late", default)).ShouldBeNull();
        (await directory.FindAsync("acme", default))!.Shard.ShouldBe("s2");
        directory.History.Select(h => h.Step).ShouldBe(["copying", "switched"]);
    }

    [Fact]
    public void A_ring_shard_without_a_store_stops_the_router()
    {
        Should.Throw<InvalidOperationException>(() => new TenantShardRouter(Ring.With("s3"), new InMemoryTenantShardDirectory(), ["s1", "s2"]))
            .Message.ShouldContain("'s3'");
    }

    [Fact]
    public void A_rebalance_lists_only_unpinned_tenants_that_the_new_ring_sends_to_the_new_shard()
    {
        var tenants = Enumerable.Range(0, 2000).Select(i => $"t{i}").ToList();
        var next = Ring.With("s3");
        var pinned = tenants.First(t => next.ShardFor(t) == "s3");

        var plan = TenantShardRouter.Rebalance(Ring, next, tenants, [new ShardEntry(pinned, "s1", ShardEntryState.Active, null, 1)]);

        plan.ShouldAllBe(m => m.To == "s3" && m.From != "s3");
        plan.Select(m => m.Tenant).ShouldNotContain(pinned);
        ((double)plan.Count / tenants.Count).ShouldBeInRange(0.25, 0.42);
    }
}
