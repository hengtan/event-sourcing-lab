using Lab.Tenancy;
using Xunit.Abstractions;

namespace Lab.BuildingBlocks.Tests;

public sealed class ConsistentHashRingTests(ITestOutputHelper output)
{
    private static readonly string[] Tenants = Enumerable.Range(0, 100_000).Select(i => $"tenant-{i}").ToArray();

    private static Dictionary<string, int> Spread(ConsistentHashRing ring) =>
        Tenants.GroupBy(ring.ShardFor).ToDictionary(g => g.Key, g => g.Count());

    private static double WorstDeviation(Dictionary<string, int> spread, int shards)
    {
        var fair = (double)Tenants.Length / shards;
        return spread.Values.Max(count => Math.Abs(count - fair) / fair);
    }

    [Fact]
    public void Virtual_nodes_spread_tenants_evenly_across_shards()
    {
        var ring = new ConsistentHashRing(["s1", "s2", "s3", "s4"]);
        var spread = Spread(ring);
        var worst = WorstDeviation(spread, 4);
        var single = WorstDeviation(Spread(new ConsistentHashRing(["s1", "s2", "s3", "s4"], virtualNodes: 1)), 4);
        output.WriteLine($"160 points per shard: {string.Join(", ", spread.OrderBy(s => s.Key).Select(s => $"{s.Key}={s.Value}"))}, worst {worst:P1}; one point per shard: worst {single:P1}");

        spread.Keys.Order().ShouldBe(["s1", "s2", "s3", "s4"]);
        worst.ShouldBeLessThan(0.10);
        single.ShouldBeGreaterThan(worst * 3);
    }

    [Fact]
    public void Adding_a_shard_moves_about_one_in_n_tenants_and_only_to_the_new_shard()
    {
        var before = new ConsistentHashRing(["s1", "s2", "s3", "s4"]);
        var after = before.With("s5");

        var moved = Tenants.Where(t => before.ShardFor(t) != after.ShardFor(t)).ToList();
        var share = (double)moved.Count / Tenants.Length;
        var modulo = Tenants.Count(t => ConsistentHashRing.Hash(t) % 4 != ConsistentHashRing.Hash(t) % 5) / (double)Tenants.Length;
        output.WriteLine($"ring moved {share:P1} of tenants; hash modulo n would move {modulo:P1}");

        moved.ShouldAllBe(t => after.ShardFor(t) == "s5");
        share.ShouldBeInRange(0.15, 0.25);
        modulo.ShouldBeGreaterThan(0.75);
    }

    [Fact]
    public void Removing_a_shard_moves_only_its_own_tenants()
    {
        var before = new ConsistentHashRing(["s1", "s2", "s3", "s4"]);
        var after = before.Without("s3");

        foreach (var tenant in Tenants)
        {
            if (before.ShardFor(tenant) != "s3")
            {
                after.ShardFor(tenant).ShouldBe(before.ShardFor(tenant));
            }
        }

        Tenants.ShouldAllBe(t => after.ShardFor(t) != "s3");
    }

    [Fact]
    public void The_placement_does_not_depend_on_the_process_on_the_order_of_shards_or_on_case()
    {
        var one = new ConsistentHashRing(["s1", "s2", "s3"]);
        var other = new ConsistentHashRing(["s3", "s1", "s2"]);

        Tenants.Take(5_000).ShouldAllBe(t => one.ShardFor(t) == other.ShardFor(t));
        one.ShardFor("ACME").ShouldBe(one.ShardFor("acme"));
        ConsistentHashRing.Hash("acme").ShouldBe(0x822b33ad87c148a0UL);
    }

    [Theory]
    [InlineData(new string[0], "at least one shard")]
    [InlineData(new[] { "s1", "s1" }, "appears twice")]
    [InlineData(new[] { "Bad_Name" }, "not a valid shard name")]
    public void A_bad_ring_is_refused(string[] shards, string message)
    {
        Should.Throw<ArgumentException>(() => new ConsistentHashRing(shards)).Message.ShouldContain(message);
    }
}
