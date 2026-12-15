using System.Text.Json;
using Lab.InMemory;
using Lab.Sagas;
using Lab.TestSupport;
using Lab.Transfers.Application;
using Lab.Transfers.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace Lab.Transfers.IntegrationTests;

/// <summary>Two replicas, each with its own Redis connection, its own gate and its own releaser, sharing one Redis line and one saga store.</summary>
public sealed class RedisWaitingRoomTests
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private static WaitingRoomSettings Settings(int batch = 10) =>
        new(true, batch, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(30), 5000, 2);

    private static Dictionary<string, int> NoTenantCap(params string[] tenants) => tenants.ToDictionary(t => t, _ => int.MaxValue);

    private sealed class Replica : IAsyncDisposable
    {
        private readonly ConnectionMultiplexer _redis;

        public Replica(string prefix, Clock clock, InMemorySagaStateStore store, int maxInFlight, WaitingRoomSettings settings)
        {
            var options = ConfigurationOptions.Parse(RequiresInfraFactAttribute.RedisConnection);
            options.AbortOnConnectFail = false;
            _redis = ConnectionMultiplexer.Connect(options);
            Room = new RedisWaitingRoom(() => Task.FromResult<IConnectionMultiplexer>(_redis), prefix, settings, clock, NullLogger<RedisWaitingRoom>.Instance);
            var admission = new TransferAdmission(new TransferAdmissionSettings(maxInFlight, 0, 5), store);
            Gate = new TransferGate(admission, Room, new QueueTokens(Key), settings, _ => 3000, clock);
            Releaser = new WaitingRoomReleaser(Room, admission, settings, NullLogger<WaitingRoomReleaser>.Instance);
        }

        public RedisWaitingRoom Room { get; }

        public TransferGate Gate { get; }

        public WaitingRoomReleaser Releaser { get; }

        public async ValueTask DisposeAsync() => await _redis.DisposeAsync();
    }

    private sealed class Pair : IAsyncDisposable
    {
        public Pair(int maxInFlight = 1000, int batch = 10)
        {
            Prefix = $"lab:test:waiting-room:{Guid.NewGuid():N}";
            Clock = new Clock(DateTimeOffset.UtcNow);
            Store = new InMemorySagaStateStore();
            A = new Replica(Prefix, Clock, Store, maxInFlight, Settings(batch));
            B = new Replica(Prefix, Clock, Store, maxInFlight, Settings(batch));
        }

        public string Prefix { get; }

        public Clock Clock { get; }

        public InMemorySagaStateStore Store { get; }

        public Replica A { get; }

        public Replica B { get; }

        public async Task OpenAsync(string tenant)
        {
            var id = Guid.NewGuid();
            await Store.SaveAsync(
                new SagaInstance(id, TransferSaga.Name, SagaStatus.Running, 0, -1,
                    JsonSerializer.Serialize(new TransferContext(id, Guid.NewGuid(), Guid.NewGuid(), 1m, tenant)), 0, null, [], Clock.GetUtcNow()),
                default);
        }

        public async Task FinishAllAsync()
        {
            foreach (var id in await Store.ListOpenAsync(1000, default))
            {
                var saga = (await Store.LoadAsync(id, default))!;
                await Store.SaveAsync(saga with { Status = SagaStatus.Completed }, default);
            }
        }

        public async ValueTask DisposeAsync()
        {
            var options = ConfigurationOptions.Parse(RequiresInfraFactAttribute.RedisConnection);
            await using (var redis = await ConnectionMultiplexer.ConnectAsync(options))
            {
                var server = redis.GetServer(redis.GetEndPoints()[0]);
                var keys = server.Keys(pattern: "{" + Prefix + "}*").ToArray();
                if (keys.Length > 0)
                {
                    await redis.GetDatabase().KeyDeleteAsync(keys);
                }
            }

            await A.DisposeAsync();
            await B.DisposeAsync();
        }
    }

    private static async Task<(int Status, JsonElement Body)> RunAsync(IResult result)
    {
        var context = new DefaultHttpContext { RequestServices = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder().Build().Services };
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await JsonSerializer.DeserializeAsync<JsonElement>(context.Response.Body));
    }

    private static async Task<string> QueuedTokenAsync(IResult? result)
    {
        result.ShouldNotBeNull();
        var (status, body) = await RunAsync(result);
        status.ShouldBe(503);
        body.GetProperty("title").GetString().ShouldBe(TransferGate.QueuedCode);
        return body.GetProperty(TransferGate.TokenField).GetString()!;
    }

    [RequiresInfraFact(6379)]
    public async Task Joins_racing_on_two_replicas_land_in_one_global_order_that_both_replicas_see_the_same_way()
    {
        await using var pair = new Pair();

        var joined = await Task.WhenAll(Enumerable.Range(0, 200).Select(i =>
            (i % 2 == 0 ? pair.A.Room : pair.B.Room).JoinAsync("a", $"c{i}", Guid.NewGuid(), 3000, default)));

        joined.Select(t => t!.Position).Order().ShouldBe(Enumerable.Range(1, 200));
        foreach (var ticket in joined)
        {
            var fromA = await pair.A.Room.FindAsync(ticket!.Id, "a", CustomerOf(joined, ticket), default);
            var fromB = await pair.B.Room.FindAsync(ticket.Id, "a", CustomerOf(joined, ticket), default);
            fromA!.Position.ShouldBe(ticket.Position);
            fromB!.Position.ShouldBe(ticket.Position);
            fromB.Queued.ShouldBe(200);
        }

        var released = new List<Guid>();
        for (var round = 0; round < 20; round++)
        {
            released.AddRange(await (round % 2 == 0 ? pair.A.Room : pair.B.Room).ReleaseAsync(10, int.MaxValue, NoTenantCap("a"), default));
        }

        released.ShouldBe(joined.OrderBy(t => t!.Position).Select(t => t!.Id));
        (await pair.B.Room.WaitingAsync(default)).ShouldBe(0);
    }

    private static string CustomerOf(TicketView?[] joined, TicketView ticket) => $"c{Array.FindIndex(joined, t => t!.Id == ticket.Id)}";

    [RequiresInfraFact(6379)]
    public async Task Two_tenants_bursting_through_different_replicas_are_released_alternately_and_each_in_its_own_arrival_order()
    {
        await using var pair = new Pair();
        var a = new List<Guid>();
        var b = new List<Guid>();
        for (var i = 0; i < 20; i++)
        {
            a.Add((await pair.A.Room.JoinAsync("a", "c-a", Guid.NewGuid(), 3000, default))!.Id);
        }

        for (var i = 0; i < 20; i++)
        {
            b.Add((await pair.B.Room.JoinAsync("b", "c-b", Guid.NewGuid(), 3000, default))!.Id);
        }

        var late = await pair.A.Room.JoinAsync("c", "c-c", Guid.NewGuid(), 3000, default);
        late!.Position.ShouldBeLessThanOrEqualTo(3);

        var batches = new List<IReadOnlyList<Guid>>();
        for (var round = 0; round < 4; round++)
        {
            batches.Add(await (round % 2 == 0 ? pair.B.Room : pair.A.Room).ReleaseAsync(10, int.MaxValue, NoTenantCap("a", "b", "c"), default));
        }

        batches[0].ShouldContain(late.Id);
        batches.Skip(1).ShouldAllBe(batch => batch.Count(a.Contains) == 5 && batch.Count(b.Contains) == 5);
        var order = batches.SelectMany(x => x).ToList();
        order.Distinct().Count().ShouldBe(order.Count);
        order.Where(a.Contains).ShouldBe(a.Take(order.Count(a.Contains)));
        order.Where(b.Contains).ShouldBe(b.Take(order.Count(b.Contains)));
    }

    [RequiresInfraFact(6379)]
    public async Task A_tenant_with_twice_the_weight_gets_twice_the_share_even_when_the_tenants_join_on_different_replicas()
    {
        await using var pair = new Pair();
        var big = new List<Guid>();
        var small = new List<Guid>();
        for (var i = 0; i < 30; i++)
        {
            big.Add((await pair.A.Room.JoinAsync("big", "c", Guid.NewGuid(), 6000, default))!.Id);
            small.Add((await pair.B.Room.JoinAsync("small", "c", Guid.NewGuid(), 3000, default))!.Id);
        }

        var batch = await pair.B.Room.ReleaseAsync(9, int.MaxValue, NoTenantCap("big", "small"), default);

        batch.Count(big.Contains).ShouldBe(6);
        batch.Count(small.Contains).ShouldBe(3);
    }

    [RequiresInfraFact(6379)]
    public async Task Releasers_running_at_once_on_both_replicas_never_hand_out_more_than_the_free_slots()
    {
        await using var pair = new Pair();
        for (var i = 0; i < 60; i++)
        {
            await pair.A.Room.JoinAsync(i % 2 == 0 ? "a" : "b", "c", Guid.NewGuid(), 3000, default);
        }

        var free = new Dictionary<string, int> { ["a"] = 4, ["b"] = 100 };
        var rounds = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            (i % 2 == 0 ? pair.A.Room : pair.B.Room).ReleaseAsync(50, 10, free, default)));

        var released = rounds.SelectMany(r => r).ToList();
        released.Count.ShouldBe(10);
        released.Distinct().Count().ShouldBe(10);
        (await pair.B.Room.ReservedAsync("a", default)).ShouldBe((10, 4));
        (await pair.A.Room.WaitingAsync(default)).ShouldBe(50);
    }

    [RequiresInfraFact(6379)]
    public async Task A_token_issued_on_one_replica_is_honoured_on_the_other_and_cannot_be_replayed_for_anything_else()
    {
        await using var pair = new Pair(maxInFlight: 1);
        await pair.OpenAsync("a");
        var transfer = Guid.NewGuid();
        var token = await QueuedTokenAsync(await pair.A.Gate.CheckAsync(transfer, "a", "alice", null, default));
        await QueuedTokenAsync(await pair.B.Gate.CheckAsync(transfer, "a", "alice", token, default));
        await QueuedTokenAsync(await pair.B.Gate.CheckAsync(Guid.NewGuid(), "a", "carol", null, default));
        await pair.FinishAllAsync();

        (await pair.B.Releaser.ReleaseOnceAsync(default)).Count.ShouldBe(1);
        (await pair.A.Releaser.ReleaseOnceAsync(default)).Count.ShouldBe(0);
        (await RunAsync(await pair.A.Gate.StatusAsync(token, "a", "alice"))).Body.GetProperty("state").GetString().ShouldBe("released");

        (await RunAsync((await pair.A.Gate.CheckAsync(Guid.NewGuid(), "a", "alice", token, default))!)).Status.ShouldBe(403);
        (await RunAsync((await pair.B.Gate.CheckAsync(transfer, "a", "mallory", token, default))!)).Status.ShouldBe(403);
        (await RunAsync((await pair.A.Gate.CheckAsync(transfer, "b", "alice", token, default))!)).Status.ShouldBe(403);

        (await pair.B.Gate.CheckAsync(transfer, "a", "alice", token, default)).ShouldBeNull();
        (await pair.A.Room.ReservedAsync("a", default)).ShouldBe((0, 0));
        (await pair.A.Gate.CheckAsync(transfer, "a", "alice", token, default)).ShouldBeNull();
        (await RunAsync((await pair.A.Gate.CheckAsync(Guid.NewGuid(), "a", "alice", token, default))!)).Status.ShouldBe(403);

        pair.Clock.Advance(TimeSpan.FromMinutes(31));

        var (status, body) = await RunAsync((await pair.B.Gate.CheckAsync(transfer, "a", "alice", token, default))!);
        status.ShouldBe(410);
        body.GetProperty("title").GetString().ShouldBe("queue_token_expired");
    }

    [RequiresInfraFact(6379)]
    public async Task Idle_tickets_and_unused_releases_expire_for_both_replicas_and_the_slot_returns()
    {
        await using var pair = new Pair(maxInFlight: 1);
        await pair.OpenAsync("a");
        var idle = await QueuedTokenAsync(await pair.A.Gate.CheckAsync(Guid.NewGuid(), "a", "idle", null, default));
        var kept = await QueuedTokenAsync(await pair.B.Gate.CheckAsync(Guid.NewGuid(), "a", "kept", null, default));
        (await RunAsync(await pair.A.Gate.StatusAsync(kept, "a", "kept"))).Body.GetProperty("position").GetInt32().ShouldBe(2);

        pair.Clock.Advance(TimeSpan.FromSeconds(20));
        (await RunAsync(await pair.A.Gate.StatusAsync(kept, "a", "kept"))).Status.ShouldBe(200);
        pair.Clock.Advance(TimeSpan.FromSeconds(15));

        (await RunAsync(await pair.B.Gate.StatusAsync(idle, "a", "idle"))).Status.ShouldBe(410);
        (await RunAsync(await pair.B.Gate.StatusAsync(kept, "a", "kept"))).Body.GetProperty("position").GetInt32().ShouldBe(1);

        await pair.FinishAllAsync();
        (await pair.A.Releaser.ReleaseOnceAsync(default)).Count.ShouldBe(1);
        (await pair.B.Room.ReservedAsync("a", default)).ShouldBe((1, 1));
        var third = await QueuedTokenAsync(await pair.B.Gate.CheckAsync(Guid.NewGuid(), "a", "third", null, default));
        (await pair.B.Releaser.ReleaseOnceAsync(default)).Count.ShouldBe(0);

        pair.Clock.Advance(TimeSpan.FromSeconds(61));

        (await pair.A.Room.ReservedAsync("a", default)).ShouldBe((0, 0));
        (await RunAsync(await pair.A.Gate.StatusAsync(kept, "a", "kept"))).Status.ShouldBe(410);
        (await RunAsync(await pair.B.Gate.StatusAsync(third, "a", "third"))).Status.ShouldBe(410);
    }

    [RequiresInfraFact(6379)]
    public async Task Keys_lost_to_eviction_never_hang_the_release_and_the_line_heals_around_them()
    {
        await using var pair = new Pair();
        var a = new List<Guid>();
        var b = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            a.Add((await pair.A.Room.JoinAsync("a", $"a{i}", Guid.NewGuid(), 3000, default))!.Id);
            b.Add((await pair.B.Room.JoinAsync("b", $"b{i}", Guid.NewGuid(), 3000, default))!.Id);
        }

        await using var redis = await ConnectionMultiplexer.ConnectAsync(RequiresInfraFactAttribute.RedisConnection);
        var db = redis.GetDatabase();
        var tag = "{" + pair.Prefix + "}";
        await db.KeyDeleteAsync($"{tag}:t:{a[0]:N}");
        await db.KeyDeleteAsync($"{tag}:tenants");
        await db.KeyDeleteAsync($"{tag}:q:b");

        (await pair.A.Room.FindAsync(a[0], "a", "a0", default)).ShouldBeNull();
        (await pair.A.Room.FindAsync(b[1], "b", "b1", default)).ShouldNotBeNull();
        var released = await pair.B.Room.ReleaseAsync(10, int.MaxValue, NoTenantCap("a", "b"), default);

        released.ShouldBe([b[0], a[1], b[1], a[2], b[2]]);
        (await pair.A.Room.WaitingAsync(default)).ShouldBe(0);
        (await pair.A.Room.WaitingTenantsAsync(default)).ShouldBeEmpty();
    }

    [RequiresInfraFact(6379)]
    public async Task The_ticket_held_for_a_transfer_belongs_to_its_tenant_and_customer_even_when_another_caller_sends_the_same_id()
    {
        await using var pair = new Pair();
        var transfer = Guid.NewGuid();
        var alice = await pair.A.Room.JoinAsync("a", "alice", transfer, 3000, default);
        var bob = await pair.B.Room.JoinAsync("b", "bob", transfer, 3000, default);

        bob!.Id.ShouldNotBe(alice!.Id);
        (await pair.B.Room.HeldForAsync("a", "alice", transfer, default)).ShouldBe(alice.Id);
        (await pair.A.Room.HeldForAsync("b", "bob", transfer, default)).ShouldBe(bob.Id);
        (await pair.A.Room.JoinAsync("a", "alice", transfer, 3000, default))!.Id.ShouldBe(alice.Id);
        (await pair.A.Room.HeldForAsync("a", "bob", transfer, default)).ShouldBeNull();
    }

    [RequiresInfraFact(6379)]
    public async Task What_redis_holds_carries_no_token_and_lives_under_one_hash_tag()
    {
        await using var pair = new Pair(maxInFlight: 1);
        await pair.OpenAsync("a");
        var token = await QueuedTokenAsync(await pair.A.Gate.CheckAsync(Guid.NewGuid(), "a", "alice", null, default));

        await using var redis = await ConnectionMultiplexer.ConnectAsync(RequiresInfraFactAttribute.RedisConnection);
        var keys = redis.GetServer(redis.GetEndPoints()[0]).Keys(pattern: "{" + pair.Prefix + "}*").Select(k => (string)k!).ToList();
        keys.ShouldNotBeEmpty();
        var dump = new List<string>();
        foreach (var key in keys.Where(k => k.Contains(":t:", StringComparison.Ordinal)))
        {
            foreach (var entry in await redis.GetDatabase().HashGetAllAsync(key))
            {
                dump.Add($"{entry.Name}={entry.Value}");
            }
        }

        string.Join('\n', dump).ShouldNotContain(token.Split('.')[1]);
        string.Join('\n', dump).ShouldNotContain(token);
    }
}
