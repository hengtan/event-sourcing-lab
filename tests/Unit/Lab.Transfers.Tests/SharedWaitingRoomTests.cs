using System.Text.Json;
using Lab.InMemory;
using Lab.Sagas;
using Lab.Transfers.Application;
using Lab.Transfers.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Transfers.Tests;

public sealed class SharedWaitingRoomTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private static WaitingRoomSettings Settings() =>
        new(true, 10, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(30), 5000, 2);

    private static async Task<(int Status, JsonElement Body)> RunAsync(IResult result)
    {
        var context = new DefaultHttpContext { RequestServices = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder().Build().Services };
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await JsonSerializer.DeserializeAsync<JsonElement>(context.Response.Body));
    }

    private static async Task OpenAsync(InMemorySagaStateStore store, string tenant)
    {
        var id = Guid.NewGuid();
        await store.SaveAsync(
            new SagaInstance(id, TransferSaga.Name, SagaStatus.Running, 0, -1,
                JsonSerializer.Serialize(new TransferContext(id, Guid.NewGuid(), Guid.NewGuid(), 1m, tenant)), 0, null, [], DateTimeOffset.UtcNow),
            default);
    }

    [Fact]
    public async Task With_redis_unreachable_admission_falls_back_to_the_plain_cap_and_never_lets_more_in()
    {
        var store = new InMemorySagaStateStore();
        var admission = new TransferAdmission(new TransferAdmissionSettings(1, 0, 5), store);
        var room = new RedisWaitingRoom(RedisWaitingRoom.Connector("127.0.0.1:1"), "lab:test", Settings(), TimeProvider.System, NullLogger<RedisWaitingRoom>.Instance);
        var gate = new TransferGate(admission, room, new QueueTokens(Key), Settings(), _ => 3000, TimeProvider.System);
        var releaser = new WaitingRoomReleaser(room, admission, Settings(), NullLogger<WaitingRoomReleaser>.Instance);
        var token = new QueueTokens(Key).Issue(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(5), "a", "alice");

        (await gate.CheckAsync(Guid.NewGuid(), "a", "alice", null, default)).ShouldBeNull();
        await OpenAsync(store, "a");

        var (status, body) = await RunAsync((await gate.CheckAsync(Guid.NewGuid(), "a", "alice", null, default))!);
        status.ShouldBe(503);
        body.GetProperty("title").GetString().ShouldBe("service_saturated");
        (await RunAsync((await gate.CheckAsync(Guid.NewGuid(), "a", "alice", token, default))!)).Body.GetProperty("title").GetString().ShouldBe("service_saturated");
        (await RunAsync(await gate.StatusAsync(token, "a", "alice"))).Status.ShouldBe(503);
        await Should.ThrowAsync<WaitingRoomUnavailableException>(() => releaser.ReleaseOnceAsync(default));
    }

    [Fact]
    public async Task The_in_memory_room_subtracts_its_own_reservations_and_skips_a_tenant_the_releaser_did_not_measure()
    {
        IWaitingRoom room = new WaitingRoom(Settings(), TimeProvider.System);
        for (var i = 0; i < 6; i++)
        {
            await room.JoinAsync(i % 2 == 0 ? "a" : "b", "c", Guid.NewGuid(), 3000, default);
        }

        (await room.ReleaseAsync(10, 2, new Dictionary<string, int> { ["a"] = 5, ["b"] = 5 }, default)).Count.ShouldBe(2);
        (await room.ReleaseAsync(10, 2, new Dictionary<string, int> { ["a"] = 5, ["b"] = 5 }, default)).Count.ShouldBe(0);
        (await room.ReleaseAsync(10, 10, new Dictionary<string, int> { ["a"] = 5 }, default)).Count.ShouldBe(2);
        (await room.WaitingTenantsAsync(default)).ShouldBe(["b"]);
    }

    [Fact]
    public void The_shared_room_is_chosen_only_by_its_own_setting_and_refuses_a_prefix_that_would_break_the_hash_tag()
    {
        IConfiguration Config(params (string Key, string Value)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

        RedisWaitingRoom.ConnectionFrom(Config(("Redis:ConnectionString", "redis:6379"))).ShouldBeNull();
        RedisWaitingRoom.ConnectionFrom(Config(("Transfers:WaitingRoom:Redis", "redis:6379"))).ShouldBe("redis:6379");
        RedisWaitingRoom.PrefixFrom(Config()).ShouldBe(RedisWaitingRoom.DefaultPrefix);
        QueueTokens.HasSharedKey(Config()).ShouldBeFalse();
        QueueTokens.HasSharedKey(Config(("Auth:SigningKey", new string('k', 48)))).ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => TransfersService.Build([], new Lab.Web.HostOverrides(Config: new Dictionary<string, string?>
        {
            ["Transfers:WaitingRoom:Enabled"] = "true",
            ["Transfers:WaitingRoom:Redis"] = "127.0.0.1:1",
        })));
        Should.Throw<InvalidOperationException>(() =>
            new RedisWaitingRoom(RedisWaitingRoom.Connector("127.0.0.1:1"), "a}b", Settings(), TimeProvider.System, NullLogger<RedisWaitingRoom>.Instance));
    }
}
