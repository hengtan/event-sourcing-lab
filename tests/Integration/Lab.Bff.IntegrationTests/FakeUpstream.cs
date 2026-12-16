using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Bff.IntegrationTests;

internal sealed record Seen(string Method, string Path, string Query, IReadOnlyDictionary<string, string> Headers, string Body)
{
    public string? Header(string name) => Headers.TryGetValue(name.ToLowerInvariant(), out var value) ? value : null;
}

internal sealed class FakeUpstream : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, bool> _validAccess = new();
    private readonly ConcurrentDictionary<string, string> _currentRefresh = new();
    private readonly ConcurrentDictionary<string, string> _familyOf = new();
    private readonly ConcurrentDictionary<string, bool> _revokedFamilies = new();
    private int _counter;
    private int _refreshCalls;
    private int _openStreams;
    private readonly Channel<string> _frames = Channel.CreateUnbounded<string>();

    public ConcurrentQueue<Seen> Requests { get; } = new();

    public string Url { get; private set; } = "";

    public int AccessSeconds { get; set; } = 300;

    public bool RejectRefresh { get; set; }

    public int RefreshCalls => Volatile.Read(ref _refreshCalls);

    public int OpenStreams => Volatile.Read(ref _openStreams);

    public TaskCompletionSource StreamClosed { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource HoldPost { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IEnumerable<Seen> To(string method, string path) => Requests.Where(r => r.Method == method && r.Path == path);

    public void InvalidateAllAccessTokens()
    {
        foreach (var key in _validAccess.Keys)
        {
            _validAccess[key] = false;
        }
    }

    public void Emit(string rawFrame) => _frames.Writer.TryWrite(rawFrame);

    public void EndStream() => _frames.Writer.TryComplete();

    public string[] IssuedAccessTokens => [.. _validAccess.Keys];

    public string[] IssuedRefreshTokens => [.. _familyOf.Keys];

    public static async Task<FakeUpstream> StartAsync()
    {
        var upstream = new FakeUpstream(WebApplication.CreateSlimBuilder(["--urls", "http://127.0.0.1:0"]));
        await upstream._app.StartAsync();
        upstream.Url = upstream._app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return upstream;
    }

    private FakeUpstream(WebApplicationBuilder builder)
    {
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding") ? await reader.ReadToEndAsync() : "";
            var headers = context.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString());
            Requests.Enqueue(new Seen(context.Request.Method, context.Request.Path, context.Request.QueryString.Value ?? "", headers, body));
            context.Items["body"] = body;
            await next();
        });
        _app.MapPost("/sessions", (HttpContext http) =>
        {
            using var json = JsonDocument.Parse((string)http.Items["body"]!);
            var password = json.RootElement.GetProperty("password").GetString();
            if (password == "wrong")
            {
                return Results.Problem(title: "identity.invalid_credentials", statusCode: 401);
            }

            if (password == "limited")
            {
                http.Response.Headers.RetryAfter = "7";
                return Results.Problem(title: "rate_limited", statusCode: 429);
            }

            return Results.Json(Issue(Guid.NewGuid().ToString("N")));
        });
        _app.MapPost("/sessions/refresh", (HttpContext http) =>
        {
            Interlocked.Increment(ref _refreshCalls);
            using var json = JsonDocument.Parse((string)http.Items["body"]!);
            var token = json.RootElement.GetProperty("refreshToken").GetString() ?? "";
            if (RejectRefresh || !_familyOf.TryGetValue(token, out var family) || _revokedFamilies.ContainsKey(family))
            {
                return Results.Problem(title: "identity.invalid_refresh_token", statusCode: 401);
            }

            if (!_currentRefresh.TryGetValue(family, out var current) || current != token)
            {
                _revokedFamilies[family] = true;
                return Results.Problem(title: "identity.invalid_refresh_token", statusCode: 401);
            }

            return Results.Json(Issue(family));
        });
        _app.MapDelete("/sessions/current", (HttpContext http) =>
        {
            if (!Authorized(http))
            {
                return Results.Problem(title: "unauthorized", statusCode: 401);
            }

            using var json = JsonDocument.Parse((string)http.Items["body"]!);
            if (json.RootElement.TryGetProperty("refreshToken", out var refresh) && refresh.GetString() is { } token && _familyOf.TryGetValue(token, out var family))
            {
                _revokedFamilies[family] = true;
            }

            _validAccess[http.Request.Headers.Authorization.ToString()["Bearer ".Length..]] = false;
            return Results.NoContent();
        });
        _app.MapGet("/accounts/{id}", (HttpContext http) => Authorized(http) ? Results.Json(new { ok = true }) : Results.Problem(title: "unauthorized", statusCode: 401));
        _app.MapPost("/accounts/{id}/deposits", async (HttpContext http) =>
        {
            if (!Authorized(http))
            {
                return Results.Problem(title: "unauthorized", statusCode: 401);
            }

            if (http.Request.Query.ContainsKey("hold"))
            {
                await HoldPost.Task.WaitAsync(http.RequestAborted);
            }

            http.Response.Headers["Idempotency-Replayed"] = "true";
            http.Response.Headers["Location"] = "/accounts/abc/deposits/1";
            return Results.Json(new { ok = true, echoed = (string)http.Items["body"]! });
        });
        _app.MapGet("/bare-404", async (HttpContext http) =>
        {
            http.Response.StatusCode = 404;
            await http.Response.StartAsync();
        });
        _app.MapGet("/always-401", () => Results.Problem(title: "upstream.says_no", statusCode: 401));
        _app.MapGet("/problem", (HttpContext http) =>
        {
            http.Response.Headers.SetCookie = "evil=1; Path=/";
            http.Response.Headers["Access-Control-Allow-Origin"] = "*";
            http.Response.Headers["X-Powered-By"] = "fake";
            http.Response.Headers.RetryAfter = "3";
            return Results.Problem(title: "account.insufficient_funds", detail: "no", statusCode: 409);
        });
        _app.MapGet("/slow", async (HttpContext http) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), http.RequestAborted);
            return Results.Ok();
        });
        _app.MapPost("/me/totp/confirm", (HttpContext http) => Authorized(http) ? Results.NoContent() : Results.Problem(title: "unauthorized", statusCode: 401));
        _app.MapPost("/customers", () => Results.Json(new { status = "accepted" }, statusCode: 202));
        _app.MapGet("/banks", () => Results.Json(new[] { new { id = "default" } }));
        _app.MapGet("/accounts/{id}/stream", async (HttpContext http) =>
        {
            if (!Authorized(http))
            {
                http.Response.StatusCode = 401;
                return;
            }

            Interlocked.Increment(ref _openStreams);
            http.Response.ContentType = "text/event-stream";
            await http.Response.WriteAsync(": open\n\n");
            await http.Response.Body.FlushAsync();
            try
            {
                await foreach (var frame in _frames.Reader.ReadAllAsync(http.RequestAborted))
                {
                    await http.Response.WriteAsync(frame);
                    await http.Response.Body.FlushAsync(http.RequestAborted);
                }
            }
            catch (OperationCanceledException)
            {
                StreamClosed.TrySetResult();
            }
            finally
            {
                Interlocked.Decrement(ref _openStreams);
            }
        });
    }

    private object Issue(string family)
    {
        var n = Interlocked.Increment(ref _counter);
        var access = $"acc-{n}-{Guid.NewGuid():N}";
        var refresh = $"ref-{n}-{Guid.NewGuid():N}";
        _validAccess[access] = true;
        _familyOf[refresh] = family;
        _currentRefresh[family] = refresh;
        return new { accessToken = access, tokenType = "Bearer", expiresInSeconds = AccessSeconds, customerId = Guid.Parse("22222222-2222-2222-2222-222222222222"), tenantId = "default", refreshToken = refresh, refreshExpiresInSeconds = 28800 };
    }

    private bool Authorized(HttpContext http)
    {
        var header = http.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.Ordinal) && _validAccess.TryGetValue(header["Bearer ".Length..], out var live) && live;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
