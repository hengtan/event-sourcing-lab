using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using Lab.Auth;
using Lab.SharedKernel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Lab.Web;

public sealed record SseFrame(string? Id, string Event, string Data, bool Final = false, DateTimeOffset? OccurredAt = null);

public sealed record StreamSettings(int MaxPerCustomer, TimeSpan Heartbeat)
{
    public const string MaxKey = "Streams:MaxPerCustomer";
    public const string HeartbeatKey = "Streams:HeartbeatSeconds";

    public static StreamSettings From(IConfiguration configuration) =>
        new(
            Math.Max(1, configuration.GetValue(MaxKey, 5)),
            TimeSpan.FromSeconds(Math.Max(0.05, configuration.GetValue(HeartbeatKey, 15.0))));
}

public sealed class StreamLimiter(StreamSettings settings)
{
    private readonly ConcurrentDictionary<string, int> _open = new(StringComparer.Ordinal);

    public int Open(string key) => _open.TryGetValue(key, out var n) ? n : 0;

    public IDisposable? TryAcquire(string key)
    {
        while (true)
        {
            var current = _open.GetOrAdd(key, 0);
            if (current >= settings.MaxPerCustomer)
            {
                return null;
            }

            if (_open.TryUpdate(key, current + 1, current))
            {
                return new Lease(this, key);
            }
        }
    }

    private void Release(string key)
    {
        while (true)
        {
            var current = _open.GetOrAdd(key, 0);
            var next = Math.Max(0, current - 1);
            if (next == 0 ? _open.TryRemove(new KeyValuePair<string, int>(key, current)) : _open.TryUpdate(key, next, current))
            {
                return;
            }
        }
    }

    private sealed class Lease(StreamLimiter owner, string key) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(key);
            }
        }
    }
}

public static class ServerSentEvents
{
    public const string ContentType = "text/event-stream";
    public const string LastEventIdHeader = "Last-Event-ID";
    public const string EndEvent = "end";
    public const string DrainingReason = "draining";

    public static IServiceCollection AddLabStreams(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = StreamSettings.From(configuration);
        services.AddSingleton(settings);
        services.AddSingleton(new StreamLimiter(settings));
        return services;
    }

    public static long? LastEventId(this HttpRequest request) =>
        long.TryParse(request.Headers[LastEventIdHeader].FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    public static string CustomerKey(this ClaimsPrincipal user) => user.Subject() ?? "anonymous";

    public static IResult TooManyStreams() =>
        Error.TooManyRequests("stream.too_many", "This customer already holds the maximum number of open streams.").ToProblem();

    public static string EndData(string reason) => $"{{\"reason\":\"{reason}\"}}";

    public const string UnnamedStream = "unnamed";

    public static Task PumpAsync(HttpContext http, IAsyncEnumerable<SseFrame> frames) => PumpAsync(http, UnnamedStream, frames);

    /// <summary>
    /// Writes the frames as Server-Sent Events until the source ends, the client leaves, the token expires or is revoked, or the
    /// host drains. While it runs the stream counts in <c>lab.sse.open_streams</c>, and every frame that carries
    /// <see cref="SseFrame.OccurredAt"/> records how long it took from the event to the flush in <c>lab.sse.delivery_latency</c>.
    /// </summary>
    public static async Task PumpAsync(HttpContext http, string stream, IAsyncEnumerable<SseFrame> frames)
    {
        var settings = http.RequestServices.GetRequiredService<StreamSettings>();
        var revocation = http.RequestServices.GetService<ITokenRevocationStore>();
        var user = http.User;
        var aborted = http.RequestAborted;
        var closing = http.RequestServices.GetService<ShutdownDrain>()?.StreamsClosing ?? CancellationToken.None;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(aborted, closing);
        var expiresAt = ExpiryOf(user);
        if (expiresAt is { } at)
        {
            var left = at - DateTimeOffset.UtcNow;
            lifetime.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
        }

        Open(http);
        var clock = http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var service = ServiceName(http);
        var tenant = user.Tenant() ?? "none";
        LabMetrics.StreamOpened(service, stream, tenant);
        Task<bool>? next = null;
        var enumerator = frames.GetAsyncEnumerator(lifetime.Token);
        try
        {
            await WriteCommentAsync(http.Response, "open", lifetime.Token);
            next = enumerator.MoveNextAsync().AsTask();
            while (true)
            {
                using var tick = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                var silence = Task.Delay(settings.Heartbeat, tick.Token);
                var first = await Task.WhenAny(next, silence);
                if (first == next)
                {
                    await tick.CancelAsync();
                    if (!await next)
                    {
                        await WriteEndAsync(http.Response, "completed");
                        return;
                    }

                    var frame = enumerator.Current;
                    await WriteAsync(http.Response, frame, lifetime.Token);
                    if (frame.OccurredAt is { } occurredAt)
                    {
                        LabMetrics.StreamDelivered(service, stream, occurredAt, clock);
                    }

                    if (frame.Final)
                    {
                        await WriteEndAsync(http.Response, "completed");
                        return;
                    }

                    next = enumerator.MoveNextAsync().AsTask();
                    continue;
                }

                await silence;
                if (await IsRevokedAsync(revocation, user, lifetime.Token))
                {
                    await WriteEndAsync(http.Response, "revoked");
                    return;
                }

                await WriteCommentAsync(http.Response, "heartbeat", lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
        {
            await WriteEndAsync(http.Response, closing.IsCancellationRequested ? DrainingReason : "token_expired");
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            try
            {
                await lifetime.CancelAsync();
                if (next is not null)
                {
                    try
                    {
                        await next;
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }

                await enumerator.DisposeAsync();
            }
            finally
            {
                LabMetrics.StreamClosed(service, stream, tenant);
            }
        }
    }

    private static string ServiceName(HttpContext http) =>
        http.RequestServices.GetService<IConfiguration>()?["Otel:ServiceName"] is { Length: > 0 } configured
            ? configured
            : http.RequestServices.GetService<IHostEnvironment>()?.ApplicationName ?? "lab";

    public static DateTimeOffset? ExpiryOf(ClaimsPrincipal user) =>
        long.TryParse(user.FindFirstValue(TokenRevocationExtensions.Expiry), NumberStyles.None, CultureInfo.InvariantCulture, out var exp)
            ? DateTimeOffset.FromUnixTimeSeconds(exp)
            : null;

    private static async Task<bool> IsRevokedAsync(ITokenRevocationStore? store, ClaimsPrincipal user, CancellationToken ct) =>
        store is not null && !user.IsService() && user.FindFirstValue(TokenRevocationExtensions.TokenId) is { Length: > 0 } id
        && await store.IsRevokedAsync(id, ct);

    private static void Open(HttpContext http)
    {
        var response = http.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.Headers.ContentType = ContentType;
        response.Headers.CacheControl = "no-store";
        response.Headers["X-Accel-Buffering"] = "no";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
    }

    public static string Format(SseFrame frame)
    {
        var text = new StringBuilder();
        if (frame.Id is not null)
        {
            text.Append("id: ").Append(frame.Id.ReplaceLineEndings("")).Append('\n');
        }

        text.Append("event: ").Append(frame.Event.ReplaceLineEndings("")).Append('\n');
        foreach (var line in frame.Data.Split('\n'))
        {
            text.Append("data: ").Append(line.TrimEnd('\r')).Append('\n');
        }

        return text.Append('\n').ToString();
    }

    private static async Task WriteAsync(HttpResponse response, SseFrame frame, CancellationToken ct)
    {
        await response.WriteAsync(Format(frame), Encoding.UTF8, ct);
        await response.Body.FlushAsync(ct);
    }

    private static async Task WriteCommentAsync(HttpResponse response, string text, CancellationToken ct)
    {
        await response.WriteAsync($": {text}\n\n", Encoding.UTF8, ct);
        await response.Body.FlushAsync(ct);
    }

    private static async Task WriteEndAsync(HttpResponse response, string reason)
    {
        try
        {
            await response.WriteAsync(Format(new SseFrame(null, EndEvent, EndData(reason))), Encoding.UTF8, CancellationToken.None);
            await response.Body.FlushAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }
}
