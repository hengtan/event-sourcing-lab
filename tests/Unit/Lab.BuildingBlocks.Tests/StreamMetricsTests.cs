using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Threading.Channels;
using Lab.Auth;
using Lab.TestSupport;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lab.BuildingBlocks.Tests;

public sealed class StreamMetricsTests
{
    private const string OpenStreams = "lab.sse.open_streams";
    private const string Delivery = "lab.sse.delivery_latency";

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Host : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Client { get; init; }
        public required Channel<SseFrame> Frames { get; init; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
        }
    }

    private static async Task<Host> StartAsync(string tenant, string service, TimeProvider clock)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["Streams:HeartbeatSeconds"] = "30";
        builder.Configuration["Otel:ServiceName"] = service;
        builder.Services.AddLabStreams(builder.Configuration);
        builder.Services.AddSingleton(clock);
        var frames = Channel.CreateUnbounded<SseFrame>();
        var app = builder.Build();
        app.Use((http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(LabClaims.Tenant, tenant)], "test"));
            return next(http);
        });
        app.MapGet("/stream", (HttpContext http) => ServerSentEvents.PumpAsync(http, "account", frames.Reader.ReadAllAsync(http.RequestAborted)));
        app.MapGet("/broken", (HttpContext http) => ServerSentEvents.PumpAsync(http, "transfer", BrokenSourceAsync(frames.Reader, http.RequestAborted)));
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new Host { App = app, Client = new HttpClient { BaseAddress = new Uri(address) }, Frames = frames };
    }

    private static async IAsyncEnumerable<SseFrame> BrokenSourceAsync(ChannelReader<SseFrame> frames, [EnumeratorCancellation] CancellationToken ct)
    {
        await frames.ReadAsync(ct);
        throw new InvalidOperationException("the store behind the stream failed");
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private static async Task<(HttpResponseMessage Response, StreamReader Reader)> OpenAsync(HttpClient client, string path = "/stream")
    {
        var response = await client.GetAsync(new Uri(path, UriKind.Relative), HttpCompletionOption.ResponseHeadersRead);
        var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        (await reader.ReadLineAsync()).ShouldBe(": open");
        return (response, reader);
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("the metric did not reach the expected value in 5 s");
            }

            await Task.Delay(20);
        }
    }

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    [Fact]
    public async Task The_open_streams_gauge_counts_each_stream_by_service_stream_and_tenant_and_drops_when_the_client_disconnects()
    {
        using var metrics = new MetricRecorder();
        var tenant = Unique("tenant");
        var service = Unique("svc");
        await using var host = await StartAsync(tenant, service, TimeProvider.System);

        var (first, firstReader) = await OpenAsync(host.Client);
        var (second, secondReader) = await OpenAsync(host.Client);

        metrics.Sum(OpenStreams, "tenant", tenant).ShouldBe(2);
        var sample = metrics.Of(OpenStreams, "tenant", tenant)[0];
        sample.Tags["service"].ShouldBe(service);
        sample.Tags["stream"].ShouldBe("account");

        firstReader.Dispose();
        first.Dispose();
        await Eventually(() => metrics.Sum(OpenStreams, "tenant", tenant) == 1);

        secondReader.Dispose();
        second.Dispose();
        await Eventually(() => metrics.Sum(OpenStreams, "tenant", tenant) == 0);
        metrics.Of(OpenStreams, "tenant", tenant).Count(s => s.Value < 0).ShouldBe(2);
    }

    [Fact]
    public async Task A_stream_that_ends_on_a_final_frame_leaves_the_gauge_where_it_started()
    {
        using var metrics = new MetricRecorder();
        var tenant = Unique("tenant");
        await using var host = await StartAsync(tenant, Unique("svc"), TimeProvider.System);

        var (response, reader) = await OpenAsync(host.Client);
        metrics.Sum(OpenStreams, "tenant", tenant).ShouldBe(1);
        await host.Frames.Writer.WriteAsync(new SseFrame("1", "transfer", "{}", Final: true));
        var tail = await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5));

        tail.ShouldContain("event: end\ndata: {\"reason\":\"completed\"}");
        await Eventually(() => metrics.Sum(OpenStreams, "tenant", tenant) == 0);
        reader.Dispose();
        response.Dispose();
    }

    [Fact]
    public async Task Delivery_latency_is_the_time_from_the_event_to_the_flush_and_frames_without_an_event_time_are_not_measured()
    {
        using var metrics = new MetricRecorder();
        var now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        var service = Unique("svc");
        await using var host = await StartAsync(Unique("tenant"), service, new FixedClock(now));

        var (response, reader) = await OpenAsync(host.Client);
        await host.Frames.Writer.WriteAsync(new SseFrame("1", "balance", "{}"));
        await host.Frames.Writer.WriteAsync(new SseFrame("2", "balance", "{}", OccurredAt: now.AddMilliseconds(-250)));
        await host.Frames.Writer.WriteAsync(new SseFrame("3", "balance", "{}", OccurredAt: now.AddSeconds(5)));
        for (var i = 0; i < 13; i++)
        {
            await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        await Eventually(() => metrics.Of(Delivery, "service", service).Count == 2);
        var samples = metrics.Of(Delivery, "service", service);
        samples[0].Value.ShouldBe(0.25, 0.0001);
        samples[0].Tags["stream"].ShouldBe("account");
        samples[1].Value.ShouldBe(0);
        reader.Dispose();
        response.Dispose();
    }

    [Fact]
    public async Task A_stream_whose_source_fails_still_leaves_the_gauge_where_it_started()
    {
        using var metrics = new MetricRecorder();
        var tenant = Unique("tenant");
        await using var host = await StartAsync(tenant, Unique("svc"), TimeProvider.System);

        var (response, reader) = await OpenAsync(host.Client, "/broken");
        metrics.Sum(OpenStreams, "tenant", tenant).ShouldBe(1);
        await host.Frames.Writer.WriteAsync(new SseFrame("1", "transfer", "{}"));

        await Eventually(() => metrics.Sum(OpenStreams, "tenant", tenant) == 0);
        metrics.Of(OpenStreams, "tenant", tenant).Count(s => s.Value < 0).ShouldBe(1);
        reader.Dispose();
        response.Dispose();
    }
}
