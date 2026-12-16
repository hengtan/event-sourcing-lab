using System.Net;
using System.Runtime.CompilerServices;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.BuildingBlocks.Tests;

public sealed class ShutdownDrainTests
{
    [Fact]
    public async Task A_stopping_service_reports_not_ready_keeps_serving_during_the_drain_and_ends_open_streams_with_draining()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration[DrainSettings.DelayKey] = "1";
        builder.Configuration[DrainSettings.GraceKey] = "5";
        var clock = new HeldClock();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddHealthChecks();
        builder.Services.AddShutdownDrain(builder.Configuration);
        builder.Services.AddLabStreams(builder.Configuration);
        await using var app = builder.Build();
        app.MapHealthEndpoints();
        app.MapGet("/stream", (HttpContext http) => ServerSentEvents.PumpAsync(http, Frames(http.RequestAborted)));
        app.MapGet("/ping", () => "pong");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        (await client.GetAsync(new Uri("/health/ready", UriKind.Relative))).StatusCode.ShouldBe(HttpStatusCode.OK);
        using var stream = await client.GetAsync(new Uri("/stream", UriKind.Relative), HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync());
        (await reader.ReadLineAsync()).ShouldBe(": open");

        var stopping = app.StopAsync();
        await clock.HeldTimer.WaitAsync(TimeSpan.FromSeconds(5));
        (await client.GetAsync(new Uri("/health/ready", UriKind.Relative))).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await client.GetAsync(new Uri("/health", UriKind.Relative))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetStringAsync(new Uri("/ping", UriKind.Relative))).ShouldBe("pong");
        stopping.IsCompleted.ShouldBeFalse();
        clock.ReleaseAll();
        var tail = await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));

        tail.ShouldContain("event: end\ndata: {\"reason\":\"draining\"}\n\n");
    }

    [Fact]
    public void Without_configuration_there_is_no_drain_delay_and_the_grace_is_the_host_default()
    {
        var settings = DrainSettings.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        settings.Delay.ShouldBe(TimeSpan.Zero);
        settings.Grace.ShouldBe(TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// A clock whose timers fire only when the test releases them, so the drain window stays open for as long as the test
    /// needs it, however slow the machine is.
    /// </summary>
    private sealed class HeldClock : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<(TimerCallback Callback, object? State)> _held = [];
        private readonly TaskCompletionSource _armed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task HeldTimer => _armed.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                _held.Add((callback, state));
            }

            _armed.TrySetResult();
            return new Held();
        }

        public void ReleaseAll()
        {
            List<(TimerCallback Callback, object? State)> due;
            lock (_gate)
            {
                due = [.. _held];
                _held.Clear();
            }

            foreach (var (callback, state) in due)
            {
                callback(state);
            }
        }

        private sealed class Held : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static async IAsyncEnumerable<SseFrame> Frames([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        yield break;
    }
}
