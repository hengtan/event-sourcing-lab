using System.Text.Json;
using Lab.InMemory;
using Lab.Sagas;
using Lab.Transfers.Application;
using Lab.Transfers.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Transfers.Tests;

public sealed class WaitingRoomTests
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private static WaitingRoomSettings Settings(int batch = 10, int maxQueued = 5000) =>
        new(true, batch, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(30), maxQueued, 2);

    private static Clock NewClock() => new(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));

    private static Dictionary<string, int> NoTenantCap(params string[] tenants) => tenants.ToDictionary(t => t, _ => int.MaxValue);

    [Fact]
    public void A_burst_from_one_tenant_does_not_starve_a_tenant_that_arrives_later()
    {
        var room = new WaitingRoom(Settings(), NewClock());
        var burst = Enumerable.Range(0, 200).Select(_ => room.Join("a", "c-a", Guid.NewGuid(), 3000)!).ToList();

        var late = Enumerable.Range(0, 5).Select(_ => room.Join("b", "c-b", Guid.NewGuid(), 3000)!).ToList();

        late[0].Position.ShouldBeLessThanOrEqualTo(2);
        late[4].Position.ShouldBeLessThanOrEqualTo(10);
        var first = room.Release(10, NoTenantCap("a", "b"));
        first.Count.ShouldBe(10);
        late.Select(t => t.Id).ShouldAllBe(id => first.Contains(id));
        first.Count(id => burst.Any(t => t.Id == id)).ShouldBe(5);
    }

    [Fact]
    public void Two_tenants_bursting_together_are_released_alternately_and_each_in_its_own_arrival_order()
    {
        var room = new WaitingRoom(Settings(), NewClock());
        var a = Enumerable.Range(0, 20).Select(_ => room.Join("a", "c-a", Guid.NewGuid(), 3000)!.Id).ToList();
        var b = Enumerable.Range(0, 20).Select(_ => room.Join("b", "c-b", Guid.NewGuid(), 3000)!.Id).ToList();

        var batches = Enumerable.Range(0, 4).Select(_ => room.Release(10, NoTenantCap("a", "b"))).ToList();

        batches.ShouldAllBe(batch => batch.Count == 10);
        batches.ShouldAllBe(batch => batch.Count(a.Contains) == 5 && batch.Count(b.Contains) == 5);
        var order = batches.SelectMany(x => x).ToList();
        order.Where(a.Contains).ShouldBe(a);
        order.Where(b.Contains).ShouldBe(b);
        room.Waiting.ShouldBe(0);
    }

    [Fact]
    public void A_tenant_with_twice_the_write_quota_gets_twice_the_share_of_each_batch()
    {
        var room = new WaitingRoom(Settings(), NewClock());
        var big = Enumerable.Range(0, 30).Select(_ => room.Join("big", "c", Guid.NewGuid(), 6000)!.Id).ToList();
        var small = Enumerable.Range(0, 30).Select(_ => room.Join("small", "c", Guid.NewGuid(), 3000)!.Id).ToList();

        var batch = room.Release(9, NoTenantCap("big", "small"));

        batch.Count(big.Contains).ShouldBe(6);
        batch.Count(small.Contains).ShouldBe(3);
    }

    [Fact]
    public void A_tenant_at_its_own_cap_keeps_its_place_and_does_not_block_the_tenants_behind_it()
    {
        var room = new WaitingRoom(Settings(), NewClock());
        var a = Enumerable.Range(0, 3).Select(_ => room.Join("a", "c", Guid.NewGuid(), 3000)!.Id).ToList();
        var b = Enumerable.Range(0, 3).Select(_ => room.Join("b", "c", Guid.NewGuid(), 3000)!.Id).ToList();

        var released = room.Release(10, new Dictionary<string, int> { ["a"] = 0, ["b"] = int.MaxValue });

        released.ShouldBe(b);
        room.Find(a[0], "a", "c")!.Position.ShouldBe(1);
        room.Release(10, NoTenantCap("a")).ShouldBe(a);
    }

    [Fact]
    public void Joining_twice_for_the_same_transfer_keeps_the_same_ticket_and_place()
    {
        var room = new WaitingRoom(Settings(), NewClock());
        var transfer = Guid.NewGuid();
        var first = room.Join("a", "c", transfer, 3000)!;
        room.Join("a", "c", Guid.NewGuid(), 3000);

        var again = room.Join("a", "c", transfer, 3000)!;

        again.Id.ShouldBe(first.Id);
        again.Position.ShouldBe(1);
        room.Waiting.ShouldBe(2);
    }

    [Fact]
    public void A_full_room_turns_new_callers_away()
    {
        var room = new WaitingRoom(Settings(maxQueued: 2), NewClock());
        room.Join("a", "c", Guid.NewGuid(), 3000).ShouldNotBeNull();
        room.Join("b", "c", Guid.NewGuid(), 3000).ShouldNotBeNull();

        room.Join("c", "c", Guid.NewGuid(), 3000).ShouldBeNull();
    }

    [Fact]
    public void A_ticket_nobody_polls_leaves_the_line_and_a_released_slot_nobody_uses_returns()
    {
        var clock = NewClock();
        var room = new WaitingRoom(Settings(), clock);
        var idle = room.Join("a", "c", Guid.NewGuid(), 3000)!;
        var kept = room.Join("a", "c", Guid.NewGuid(), 3000)!;
        clock.Advance(TimeSpan.FromSeconds(20));
        room.Find(kept.Id, "a", "c").ShouldNotBeNull();
        clock.Advance(TimeSpan.FromSeconds(15));

        room.Find(idle.Id, "a", "c").ShouldBeNull();
        room.Release(10, NoTenantCap("a")).ShouldBe([kept.Id]);
        room.Reserved("a").ShouldBe((1, 1));

        clock.Advance(TimeSpan.FromSeconds(61));

        room.Reserved("a").ShouldBe((0, 0));
        room.Find(kept.Id, "a", "c").ShouldBeNull();
    }

    [Fact]
    public void A_token_reads_back_only_for_the_same_tenant_and_customer_and_only_before_it_expires()
    {
        var tokens = new QueueTokens(Key);
        var ticket = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var token = tokens.Issue(ticket, now.AddMinutes(5), "a", "alice");

        tokens.Read(token, "a", "alice", now).ShouldBe((TokenCheck.Valid, ticket));
        tokens.Read(token, "a", "bob", now).Check.ShouldBe(TokenCheck.Invalid);
        tokens.Read(token, "b", "alice", now).Check.ShouldBe(TokenCheck.Invalid);
        tokens.Read(token, "a", "alice", now.AddMinutes(6)).Check.ShouldBe(TokenCheck.Expired);
        new QueueTokens(Enumerable.Repeat((byte)7, 32).ToArray()).Read(token, "a", "alice", now).Check.ShouldBe(TokenCheck.Invalid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-token")]
    [InlineData("a.b.c")]
    [InlineData("%%%.###")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA.AAAA")]
    public void Garbage_is_an_invalid_token_and_never_throws(string token)
    {
        new QueueTokens(Key).Read(token, "a", "alice", DateTimeOffset.UtcNow).Check.ShouldBe(TokenCheck.Invalid);
    }

    [Fact]
    public void A_token_whose_expiry_was_pushed_forward_no_longer_matches_its_signature()
    {
        var tokens = new QueueTokens(Key);
        var now = DateTimeOffset.UtcNow;
        var token = tokens.Issue(Guid.NewGuid(), now.AddSeconds(1), "a", "alice");
        var parts = token.Split('.');
        var payload = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(parts[0]);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(16), now.AddDays(1).ToUnixTimeSeconds());
        var forged = $"{Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(payload)}.{parts[1]}";

        tokens.Read(forged, "a", "alice", now.AddMinutes(1)).Check.ShouldBe(TokenCheck.Invalid);
    }

    [Fact]
    public void The_signing_key_comes_from_its_own_setting_or_from_the_auth_key_and_refuses_a_short_one()
    {
        IConfiguration Config(params (string Key, string Value)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

        var auth = new string('k', 48);
        QueueTokens.KeyFrom(Config(("Auth:SigningKey", auth))).ShouldBe(QueueTokens.KeyFrom(Config(("Auth:SigningKey", auth))));
        QueueTokens.KeyFrom(Config(("Auth:SigningKey", auth))).ShouldNotBe(System.Text.Encoding.UTF8.GetBytes(auth));
        Should.Throw<InvalidOperationException>(() => QueueTokens.KeyFrom(Config(("Transfers:WaitingRoom:SigningKey", "short"))));
    }

    private sealed class Gate
    {
        public Gate(int maxInFlight, int perTenant = 0)
        {
            Clock = NewClock();
            Store = new InMemorySagaStateStore();
            Admission = new TransferAdmission(new TransferAdmissionSettings(maxInFlight, perTenant, 5), Store);
            Room = new WaitingRoom(Settings(batch: 10), Clock);
            Tokens = new QueueTokens(Key);
            Subject = new TransferGate(Admission, Room, Tokens, Settings(batch: 10), _ => 3000, Clock);
            Releaser = new WaitingRoomReleaser(Room, Admission, Settings(batch: 10), NullLogger<WaitingRoomReleaser>.Instance);
        }

        public Clock Clock { get; }
        public InMemorySagaStateStore Store { get; }
        public TransferAdmission Admission { get; }
        public WaitingRoom Room { get; }
        public QueueTokens Tokens { get; }
        public TransferGate Subject { get; }
        public WaitingRoomReleaser Releaser { get; }

        public async Task OpenAsync(string tenant, Guid? id = null)
        {
            var transfer = id ?? Guid.NewGuid();
            await Store.SaveAsync(
                new SagaInstance(transfer, TransferSaga.Name, SagaStatus.Running, 0, -1,
                    JsonSerializer.Serialize(new TransferContext(transfer, Guid.NewGuid(), Guid.NewGuid(), 1m, tenant)), 0, null, [], Clock.GetUtcNow()),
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

    [Fact]
    public async Task Below_capacity_with_nobody_waiting_a_transfer_goes_straight_in()
    {
        var gate = new Gate(maxInFlight: 2);

        (await gate.Subject.CheckAsync(Guid.NewGuid(), "a", "alice", null, default)).ShouldBeNull();
    }

    [Fact]
    public async Task At_capacity_the_caller_gets_a_queue_token_with_its_position_instead_of_a_bare_503()
    {
        var gate = new Gate(maxInFlight: 1);
        await gate.OpenAsync("a");

        var (status, body) = await RunAsync((await gate.Subject.CheckAsync(Guid.NewGuid(), "a", "alice", null, default))!);

        status.ShouldBe(503);
        body.GetProperty("title").GetString().ShouldBe("transfer_queued");
        body.GetProperty("position").GetInt32().ShouldBe(1);
        body.GetProperty("queued").GetInt32().ShouldBe(1);
        body.GetProperty("retryAfterSeconds").GetInt32().ShouldBe(2);
        body.GetProperty("queueToken").GetString()!.Length.ShouldBeLessThanOrEqualTo(QueueTokens.MaxLength);
    }

    [Fact]
    public async Task A_waiting_token_cannot_skip_the_line_and_a_newcomer_cannot_pass_the_people_waiting()
    {
        var gate = new Gate(maxInFlight: 1);
        await gate.OpenAsync("a");
        var transfer = Guid.NewGuid();
        var token = await QueuedTokenAsync(await gate.Subject.CheckAsync(transfer, "a", "alice", null, default));
        await gate.FinishAllAsync();

        await QueuedTokenAsync(await gate.Subject.CheckAsync(transfer, "a", "alice", token, default));
        await QueuedTokenAsync(await gate.Subject.CheckAsync(Guid.NewGuid(), "a", "carol", null, default));

        (await gate.Releaser.ReleaseOnceAsync(default)).Count.ShouldBe(1);
        (await gate.Subject.CheckAsync(transfer, "a", "alice", token, default)).ShouldBeNull();
    }

    [Fact]
    public async Task A_released_token_admits_only_its_own_transfer_for_its_own_customer_and_tenant()
    {
        var gate = new Gate(maxInFlight: 1);
        await gate.OpenAsync("a");
        var transfer = Guid.NewGuid();
        var token = await QueuedTokenAsync(await gate.Subject.CheckAsync(transfer, "a", "alice", null, default));
        await gate.FinishAllAsync();
        await gate.Releaser.ReleaseOnceAsync(default);

        (await RunAsync((await gate.Subject.CheckAsync(transfer, "a", "mallory", token, default))!)).ShouldSatisfyAllConditions(
            r => r.Status.ShouldBe(403), r => r.Body.GetProperty("title").GetString().ShouldBe("queue_token_invalid"));
        (await RunAsync((await gate.Subject.CheckAsync(transfer, "b", "alice", token, default))!)).Status.ShouldBe(403);
        (await RunAsync((await gate.Subject.CheckAsync(Guid.NewGuid(), "a", "alice", token, default))!)).Status.ShouldBe(403);
        (await RunAsync((await gate.Subject.CheckAsync(transfer, "a", "alice", token + "x", default))!)).Status.ShouldBe(403);

        (await gate.Subject.CheckAsync(transfer, "a", "alice", token, default)).ShouldBeNull();
        (await gate.Subject.CheckAsync(transfer, "a", "alice", token, default)).ShouldBeNull();
        gate.Room.Reserved("a").ShouldBe((0, 0));
    }

    [Fact]
    public async Task An_expired_token_is_refused_with_410_and_the_status_endpoint_agrees()
    {
        var gate = new Gate(maxInFlight: 1);
        await gate.OpenAsync("a");
        var token = await QueuedTokenAsync(await gate.Subject.CheckAsync(Guid.NewGuid(), "a", "alice", null, default));
        (await RunAsync(await gate.Subject.StatusAsync(token, "a", "alice"))).Status.ShouldBe(200);

        gate.Clock.Advance(TimeSpan.FromMinutes(31));

        var (status, body) = await RunAsync((await gate.Subject.CheckAsync(Guid.NewGuid(), "a", "alice", token, default))!);
        status.ShouldBe(410);
        body.GetProperty("title").GetString().ShouldBe("queue_token_expired");
        (await RunAsync(await gate.Subject.StatusAsync(token, "a", "alice"))).Status.ShouldBe(410);
        (await RunAsync(await gate.Subject.StatusAsync(token, "a", "bob"))).Status.ShouldBe(403);
    }

    [Fact]
    public async Task The_status_endpoint_shows_the_position_then_the_release_with_its_deadline()
    {
        var gate = new Gate(maxInFlight: 1);
        await gate.OpenAsync("a");
        var first = await QueuedTokenAsync(await gate.Subject.CheckAsync(Guid.NewGuid(), "a", "alice", null, default));
        var second = await QueuedTokenAsync(await gate.Subject.CheckAsync(Guid.NewGuid(), "a", "bob", null, default));

        var (_, waiting) = await RunAsync(await gate.Subject.StatusAsync(second, "a", "bob"));
        waiting.GetProperty("state").GetString().ShouldBe("waiting");
        waiting.GetProperty("position").GetInt32().ShouldBe(2);
        waiting.GetProperty("estimatedWaitSeconds").GetInt32().ShouldBeGreaterThan(0);

        await gate.FinishAllAsync();
        await gate.Releaser.ReleaseOnceAsync(default);

        var (_, released) = await RunAsync(await gate.Subject.StatusAsync(first, "a", "alice"));
        released.GetProperty("state").GetString().ShouldBe("released");
        released.GetProperty("submitBefore").GetDateTimeOffset().ShouldBe(gate.Clock.GetUtcNow().AddSeconds(60));
        (await RunAsync(await gate.Subject.StatusAsync(second, "a", "bob"))).Body.GetProperty("position").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task Released_slots_count_as_taken_so_the_release_never_goes_past_the_cap()
    {
        var gate = new Gate(maxInFlight: 3);
        for (var i = 0; i < 3; i++)
        {
            await gate.OpenAsync("a");
        }

        for (var i = 0; i < 5; i++)
        {
            await QueuedTokenAsync(await gate.Subject.CheckAsync(Guid.NewGuid(), "a", $"c{i}", null, default));
        }

        await gate.FinishAllAsync();
        (await gate.Releaser.ReleaseOnceAsync(default)).Count.ShouldBe(3);
        (await gate.Releaser.ReleaseOnceAsync(default)).Count.ShouldBe(0);
        await QueuedTokenAsync(await gate.Subject.CheckAsync(Guid.NewGuid(), "b", "dave", null, default));
    }

    [Fact]
    public async Task A_transfer_that_already_started_is_never_queued_even_when_the_room_is_full()
    {
        var gate = new Gate(maxInFlight: 1);
        var known = Guid.NewGuid();
        await gate.OpenAsync("a", known);
        await QueuedTokenAsync(await gate.Subject.CheckAsync(Guid.NewGuid(), "a", "alice", null, default));

        (await gate.Subject.CheckAsync(known, "a", "alice", null, default)).ShouldBeNull();
    }

    [Fact]
    public async Task With_the_room_off_the_old_bare_503_comes_back()
    {
        var clock = NewClock();
        var store = new InMemorySagaStateStore();
        var admission = new TransferAdmission(new TransferAdmissionSettings(1, 0, 5), store);
        var off = Settings() with { Enabled = false };
        var gate = new TransferGate(admission, new WaitingRoom(off, clock), new QueueTokens(Key), off, _ => 1, clock);
        await store.SaveAsync(new SagaInstance(Guid.NewGuid(), TransferSaga.Name, SagaStatus.Running, 0, -1,
            JsonSerializer.Serialize(new TransferContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1m, "a")), 0, null, [], clock.GetUtcNow()), default);

        var (status, body) = await RunAsync((await gate.CheckAsync(Guid.NewGuid(), "a", "alice", null, default))!);

        status.ShouldBe(503);
        body.GetProperty("title").GetString().ShouldBe("service_saturated");
    }

    [Fact]
    public void Settings_default_to_off_and_reject_nonsense()
    {
        WaitingRoomSettings.From(new ConfigurationBuilder().Build()).Enabled.ShouldBeFalse();
        var bad = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Transfers:WaitingRoom:IdleSeconds"] = "1" }).Build();
        Should.Throw<InvalidOperationException>(() => WaitingRoomSettings.From(bad));
    }
}
