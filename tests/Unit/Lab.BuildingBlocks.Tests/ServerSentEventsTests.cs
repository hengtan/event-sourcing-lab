using Lab.Web;
using Microsoft.Extensions.Configuration;

namespace Lab.BuildingBlocks.Tests;

public sealed class ServerSentEventsTests
{
    private static StreamLimiter Limiter(int max) => new(new StreamSettings(max, TimeSpan.FromSeconds(15)));

    [Fact]
    public void A_customer_cannot_hold_more_than_the_cap_and_a_released_slot_is_reusable()
    {
        var limiter = Limiter(2);

        var a = limiter.TryAcquire("c1");
        var b = limiter.TryAcquire("c1");
        var refused = limiter.TryAcquire("c1");
        var other = limiter.TryAcquire("c2");

        a.ShouldNotBeNull();
        b.ShouldNotBeNull();
        refused.ShouldBeNull();
        other.ShouldNotBeNull();
        limiter.Open("c1").ShouldBe(2);
        a.Dispose();
        limiter.Open("c1").ShouldBe(1);
        limiter.TryAcquire("c1").ShouldNotBeNull();
    }

    [Fact]
    public void Releasing_twice_frees_only_one_slot()
    {
        var limiter = Limiter(2);
        var a = limiter.TryAcquire("c")!;
        limiter.TryAcquire("c").ShouldNotBeNull();

        a.Dispose();
        a.Dispose();

        limiter.Open("c").ShouldBe(1);
    }

    [Fact]
    public async Task Concurrent_attempts_never_exceed_the_cap()
    {
        var limiter = Limiter(5);

        var leases = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() => limiter.TryAcquire("c"))));

        leases.Count(l => l is not null).ShouldBe(5);
        limiter.Open("c").ShouldBe(5);
    }

    [Fact]
    public void A_frame_is_written_as_id_event_and_data_lines_ended_by_a_blank_line()
    {
        ServerSentEvents.Format(new SseFrame("7", "balance", "{\"a\":1}")).ShouldBe("id: 7\nevent: balance\ndata: {\"a\":1}\n\n");
        ServerSentEvents.Format(new SseFrame(null, "end", "x")).ShouldBe("event: end\ndata: x\n\n");
    }

    [Fact]
    public void A_payload_with_line_breaks_cannot_inject_another_frame()
    {
        ServerSentEvents.Format(new SseFrame("1\nid: 9", "e\nevent: evil", "a\n\nevent: evil")).ShouldBe("id: 1id: 9\nevent: eevent: evil\ndata: a\ndata: \ndata: event: evil\n\n");
    }

    [Fact]
    public void Settings_default_to_five_streams_and_a_fifteen_second_heartbeat_and_are_overridable()
    {
        var defaults = StreamSettings.From(new ConfigurationBuilder().Build());
        var set = StreamSettings.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [StreamSettings.MaxKey] = "2",
            [StreamSettings.HeartbeatKey] = "0.5",
        }).Build());

        defaults.ShouldBe(new StreamSettings(5, TimeSpan.FromSeconds(15)));
        set.ShouldBe(new StreamSettings(2, TimeSpan.FromMilliseconds(500)));
    }
}
