using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lab.Gateway.IntegrationTests;

/// <summary>A stand-in for one Accounts replica on a real port: it answers who it is, can be made unready, slow, or killed.</summary>
public sealed class Replica : IAsyncDisposable
{
    private readonly WebApplication _app;
    private int _hits;
    private volatile bool _ready = true;

    private Replica(string name, WebApplication app)
    {
        Name = name;
        _app = app;
    }

    public string Name { get; }

    public string Address { get; private set; } = "";

    public int Hits => Volatile.Read(ref _hits);

    public TimeSpan Delay { get; set; }

    public TaskCompletionSource SlowEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource SlowRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource StreamSecond { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConcurrentDictionary<string, int> Keys { get; } = new(StringComparer.Ordinal);

    public bool Ready
    {
        get => _ready;
        set => _ready = value;
    }

    public static async Task<Replica> StartAsync(string name)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var replica = new Replica(name, app);
        replica.Map(app);
        await app.StartAsync();
        replica.Address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return replica;
    }

    public async Task KillAsync()
    {
        using var now = new CancellationTokenSource();
        await now.CancelAsync();
        try
        {
            await _app.StopAsync(now.Token);
        }
        catch (OperationCanceledException)
        {
        }

        await _app.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await KillAsync();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Map(WebApplication app)
    {
        app.MapGet("/health/ready", () => _ready ? Results.Ok() : Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
        app.MapGet("/who", async (CancellationToken ct) =>
        {
            Interlocked.Increment(ref _hits);
            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, ct);
            }

            return Results.Text(Name);
        });
        app.MapPost("/write", async (HttpRequest request, CancellationToken ct) =>
        {
            Interlocked.Increment(ref _hits);
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(ct);
            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, ct);
            }

            Keys.AddOrUpdate(request.Headers["Idempotency-Key"].ToString(), 1, (_, n) => n + 1);
            return Results.Text($"{Name}:{body}");
        });
        app.MapGet("/slow", async () =>
        {
            Interlocked.Increment(ref _hits);
            SlowEntered.TrySetResult();
            await SlowRelease.Task;
            return Results.Text($"{Name}:done");
        });
        app.MapGet("/stream", async (HttpContext http) =>
        {
            http.Response.ContentType = "text/event-stream";
            await Send(http, ": open\n\n");
            await Send(http, "id: 1\nevent: balance\ndata: {\"n\":1}\n\n");
            await StreamSecond.Task.WaitAsync(http.RequestAborted);
            await Send(http, "id: 2\nevent: balance\ndata: {\"n\":2}\n\n");
            await Send(http, "event: end\ndata: {\"reason\":\"completed\"}\n\n");
        });
        app.MapGet("/stream-open", async (HttpContext http) =>
        {
            http.Response.ContentType = "text/event-stream";
            await Send(http, ": open\n\n");
            await Send(http, "id: 1\nevent: balance\ndata: {\"n\":1}\n\n");
            try
            {
                await Task.Delay(Timeout.Infinite, http.RequestAborted);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private static async Task Send(HttpContext http, string text)
    {
        await http.Response.WriteAsync(text, Encoding.UTF8, http.RequestAborted);
        await http.Response.Body.FlushAsync(http.RequestAborted);
    }
}
