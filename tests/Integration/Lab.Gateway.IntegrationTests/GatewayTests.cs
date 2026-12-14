using System.Diagnostics;
using System.Net;
using System.Text;
using Xunit.Abstractions;
using Yarp.ReverseProxy.Model;

namespace Lab.Gateway.IntegrationTests;

public sealed class GatewayTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Requests_spread_across_every_replica()
    {
        await using var r1 = await Replica.StartAsync("r1");
        await using var r2 = await Replica.StartAsync("r2");
        await using var r3 = await Replica.StartAsync("r3");
        await using var gateway = await Gateway.StartAsync([r1, r2, r3]);

        for (var i = 0; i < 300; i++)
        {
            (await gateway.Client.GetAsync(new Uri("/who", UriKind.Relative))).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        (r1.Hits + r2.Hits + r3.Hits).ShouldBe(300);
        foreach (var replica in new[] { r1, r2, r3 })
        {
            replica.Hits.ShouldBeGreaterThan(50, $"{replica.Name} got {replica.Hits} of 300");
        }
    }

    [Fact]
    public async Task A_replica_that_reports_not_ready_stops_getting_traffic_and_gets_it_back_when_ready()
    {
        await using var r1 = await Replica.StartAsync("r1");
        await using var r2 = await Replica.StartAsync("r2");
        await using var r3 = await Replica.StartAsync("r3");
        await using var gateway = await Gateway.StartAsync([r1, r2, r3]);
        await Gateway.Until(() => gateway.Active(2) == DestinationHealth.Healthy, "r2 probed healthy");

        r2.Ready = false;
        await Gateway.Until(() => gateway.Active(2) == DestinationHealth.Unhealthy, "r2 ejected by the active probe");
        var before = r2.Hits;
        for (var i = 0; i < 100; i++)
        {
            (await gateway.Client.GetAsync(new Uri("/who", UriKind.Relative))).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        r2.Hits.ShouldBe(before);

        r2.Ready = true;
        await Gateway.Until(() => gateway.Active(2) == DestinationHealth.Healthy, "r2 back after a good probe");
        for (var i = 0; i < 100; i++)
        {
            (await gateway.Client.GetAsync(new Uri("/who", UriKind.Relative))).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        r2.Hits.ShouldBeGreaterThan(before);
    }

    [Fact]
    public async Task Consecutive_transport_failures_eject_a_replica_passively_and_the_reads_are_replayed_elsewhere()
    {
        await using var r1 = await Replica.StartAsync("r1");
        await using var r2 = await Replica.StartAsync("r2");
        await using var gateway = await Gateway.StartAsync([r1, r2], new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:accounts:HealthCheck:Active:Enabled"] = "false",
            ["ReverseProxy:Clusters:accounts:HealthCheck:Passive:ReactivationPeriod"] = "00:00:01",
        });

        await r1.KillAsync();
        for (var i = 0; i < 40; i++)
        {
            var response = await gateway.Client.GetAsync(new Uri("/who", UriKind.Relative));
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync()).ShouldBe("r2");
        }

        gateway.Passive(1).ShouldBe(DestinationHealth.Unhealthy);
        await Gateway.Until(() => gateway.Passive(1) == DestinationHealth.Unknown, "r1 reactivated after the period", 5_000);
    }

    [Fact]
    public async Task Killing_a_replica_under_load_fails_no_read_and_no_keyed_write()
    {
        await using var r1 = await Replica.StartAsync("r1");
        await using var r2 = await Replica.StartAsync("r2");
        await using var r3 = await Replica.StartAsync("r3");
        foreach (var replica in new[] { r1, r2, r3 })
        {
            replica.Delay = TimeSpan.FromMilliseconds(20);
        }

        await using var gateway = await Gateway.StartAsync([r1, r2, r3]);
        var sent = new int[3];
        var failed = new int[3];
        using var stop = new CancellationTokenSource();
        var workers = Enumerable.Range(0, 16).Select(w => Task.Run(async () =>
        {
            for (var n = 0; !stop.IsCancellationRequested; n++)
            {
                var kind = n % 3;
                using var request = kind == 0
                    ? new HttpRequestMessage(HttpMethod.Get, new Uri("/who", UriKind.Relative))
                    : new HttpRequestMessage(HttpMethod.Post, new Uri("/write", UriKind.Relative)) { Content = new StringContent($"w{w}-{n}") };
                if (kind == 1)
                {
                    request.Headers.Add("Idempotency-Key", $"k-{w}-{n}");
                }

                using var response = await gateway.Client.SendAsync(request);
                Interlocked.Increment(ref sent[kind]);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    Interlocked.Increment(ref failed[kind]);
                }
            }
        })).ToArray();

        await Task.Delay(1000);
        var hitsBeforeKill = r1.Hits;
        await r1.KillAsync();
        await Task.Delay(2000);
        await stop.CancelAsync();
        await Task.WhenAll(workers);
        output.WriteLine($"reads {sent[0]} sent {failed[0]} failed; keyed writes {sent[1]} sent {failed[1]} failed; unkeyed writes {sent[2]} sent {failed[2]} failed");

        hitsBeforeKill.ShouldBeGreaterThan(0);
        (sent[0] + sent[1]).ShouldBeGreaterThan(500);
        failed[0].ShouldBe(0);
        failed[1].ShouldBe(0);
        failed[2].ShouldBeLessThanOrEqualTo(16);
    }

    [Fact]
    public async Task A_write_without_an_idempotency_key_is_not_replayed()
    {
        await using var r1 = await Replica.StartAsync("r1");
        await using var gateway = await Gateway.StartAsync([r1], new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:accounts:HealthCheck:Active:Enabled"] = "false",
        });
        await r1.KillAsync();

        var response = await gateway.Client.PostAsync(new Uri("/write", UriKind.Relative), new StringContent("x"));

        response.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
    }

    [Fact]
    public async Task Server_sent_events_cross_the_gateway_one_at_a_time_without_buffering()
    {
        await using var r1 = await Replica.StartAsync("r1");
        await using var gateway = await Gateway.StartAsync([r1]);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/stream", UriKind.Relative));
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await gateway.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/event-stream");
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());

        var first = await ReadUntilAsync(reader, "data: {\"n\":1}", TimeSpan.FromSeconds(5));
        r1.StreamSecond.Task.IsCompleted.ShouldBeFalse();
        first.ShouldContain("id: 1");

        r1.StreamSecond.SetResult();
        var rest = await ReadUntilAsync(reader, "\"reason\":\"completed\"", TimeSpan.FromSeconds(5));
        rest.ShouldContain("data: {\"n\":2}");
    }

    [Fact]
    public async Task Draining_reports_not_ready_and_lets_an_in_flight_request_finish()
    {
        await using var r1 = await Replica.StartAsync("r1");
        await using var gateway = await Gateway.StartAsync([r1], new Dictionary<string, string?> { ["Shutdown:DrainSeconds"] = "1" });
        (await gateway.Client.GetAsync(new Uri("/health/ready", UriKind.Relative))).StatusCode.ShouldBe(HttpStatusCode.OK);

        var inFlight = gateway.Client.GetAsync(new Uri("/slow", UriKind.Relative));
        await r1.SlowEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = gateway.StopAsync();
        (await gateway.Client.GetAsync(new Uri("/health/ready", UriKind.Relative))).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        await Task.Delay(1500);
        r1.SlowRelease.SetResult();

        var response = await inFlight;
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe("r1:done");
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Draining_ends_an_open_event_stream_with_an_end_event_instead_of_a_reset()
    {
        await using var r1 = await Replica.StartAsync("r1");
        await using var gateway = await Gateway.StartAsync([r1], new Dictionary<string, string?> { ["Shutdown:DrainSeconds"] = "0.2" });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/stream-open", UriKind.Relative));
        using var response = await gateway.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        await ReadUntilAsync(reader, "data: {\"n\":1}", TimeSpan.FromSeconds(5));

        var clock = Stopwatch.StartNew();
        var stopping = gateway.StopAsync();
        var tail = await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));

        tail.ShouldContain("event: end\ndata: {\"reason\":\"draining\"}\n\n");
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    private static async Task<string> ReadUntilAsync(StreamReader reader, string marker, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var seen = new StringBuilder();
        while (!seen.ToString().Contains(marker, StringComparison.Ordinal))
        {
            var line = await reader.ReadLineAsync(cts.Token) ?? throw new EndOfStreamException($"stream ended before '{marker}': {seen}");
            seen.Append(line).Append('\n');
        }

        return seen.ToString();
    }
}
