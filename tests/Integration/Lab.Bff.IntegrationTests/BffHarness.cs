using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Lab.Bff;
using Lab.Bff.Host;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lab.Bff.IntegrationTests;

internal sealed class CapturedLogs : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Sink(this);

    public void Dispose()
    {
    }

    private sealed class Sink(CapturedLogs owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Lines.Enqueue(formatter(state, exception) + exception);
    }
}

internal sealed class DownStore : ISessionStore
{
    private static SessionStoreUnavailableException Down() => new("down");

    public Task CreateAsync(SessionRecord record, TimeSpan timeToLive, CancellationToken ct) => throw Down();

    public Task<SessionRecord?> GetAsync(string id, CancellationToken ct) => throw Down();

    public Task<bool> ReplaceAsync(SessionRecord next, long expectedVersion, TimeSpan timeToLive, CancellationToken ct) => throw Down();

    public Task<bool> TouchAsync(string id, DateTimeOffset seenAt, TimeSpan timeToLive, CancellationToken ct) => throw Down();

    public Task DeleteAsync(string id, CancellationToken ct) => throw Down();

    public Task<IAsyncDisposable?> TryLockAsync(string id, TimeSpan lease, CancellationToken ct) => throw Down();
}

internal sealed class RunningBff : IAsyncDisposable
{
    public const string SessionKey = "integration-test-session-key-0123456789";
    public const string Origin = "http://localhost:5173";

    private readonly WebApplication _app;

    public string Url { get; }

    public CapturedLogs Logs { get; } = new();

    public IServiceProvider Services => _app.Services;

    private RunningBff(WebApplication app, string url, CapturedLogs logs)
    {
        _app = app;
        Url = url;
        Logs = logs;
    }

    public static async Task<RunningBff> StartAsync(FakeUpstream upstream, Dictionary<string, string?>? extra = null, Action<IServiceCollection>? services = null)
    {
        var logs = new CapturedLogs();
        var config = new Dictionary<string, string?>
        {
            ["Bff:SessionKey"] = SessionKey,
            ["Bff:SecureCookies"] = "false",
            ["RateLimit:Global:Permit"] = "100000",
            ["RateLimit:Write:Permit"] = "100000",
        };
        foreach (var service in ProxyRules.Services)
        {
            config[$"Bff:Upstreams:{service}"] = upstream.Url;
        }

        foreach (var (key, value) in extra ?? [])
        {
            config[key] = value;
        }

        var app = BffHost.Build([], new HostOverrides(
            Config: config,
            WebHost: b => b.UseUrls("http://127.0.0.1:0"),
            Services: s =>
            {
                s.AddLogging(b => b.AddProvider(logs));
                services?.Invoke(s);
            }));
        await app.StartAsync();
        return new RunningBff(app, app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First(), logs);
    }

    public Browser Browser() => new(Url);

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

internal sealed class Browser : IDisposable
{
    private readonly HttpClient _http;

    public HttpClient Http => _http;

    public Browser(string baseUrl) =>
        _http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(30) };

    public string? Cookie { get; set; }

    public string? LastSetCookie { get; private set; }

    public async Task<HttpResponseMessage> SendAsync(string method, string path, object? json = null, Action<HttpRequestMessage>? tweak = null, bool csrf = true, bool origin = true, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (json is not null)
        {
            request.Content = json is string raw ? new StringContent(raw, Encoding.UTF8, "application/json") : JsonContent.Create(json);
        }

        if (csrf)
        {
            request.Headers.Add("X-Lab-Csrf", "1");
        }

        if (origin)
        {
            request.Headers.Add("Origin", RunningBff.Origin);
        }

        if (Cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", Cookie);
        }

        tweak?.Invoke(request);
        var response = await _http.SendAsync(request, completion, ct);
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            LastSetCookie = cookies.First();
        }

        return response;
    }

    public async Task<HttpResponseMessage> LoginAsync(string email = "ana@example.com", string password = "a long enough password")
    {
        var response = await SendAsync("POST", "/bff/session", new { email, password });
        if (response.IsSuccessStatusCode)
        {
            Cookie = LastSetCookie!.Split(';')[0];
        }

        return response;
    }

    public string? SessionId => Cookie?.Split('=', 2)[1];

    public void Dispose() => _http.Dispose();
}

internal static class Body
{
    public static async Task<string> TextAsync(this HttpResponseMessage response) => await response.Content.ReadAsStringAsync();

    public static async Task<string?> ProblemTitleAsync(this HttpResponseMessage response)
    {
        using var json = System.Text.Json.JsonDocument.Parse(await response.TextAsync());
        return json.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null;
    }
}

internal static class Sse
{
    public static Task<Lab.TestSupport.SseReader> Open(Browser browser, string path, string? lastEventId = null) =>
        Lab.TestSupport.SseReader.OpenAsync(browser.Http, path, null, lastEventId, configure: request =>
        {
            if (browser.Cookie is not null)
            {
                request.Headers.TryAddWithoutValidation("Cookie", browser.Cookie);
            }
        });
}
