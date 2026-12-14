using System.Text;
using Lab.Web;
using Microsoft.AspNetCore.Http.Features;

namespace Lab.Gateway;

/// <summary>
/// Lets the gateway end a proxied event stream on its own terms when it shuts down. When the drain tells streams to close, a response
/// that is text/event-stream gets an end event (reason draining) at the next frame boundary, the upstream call is cancelled and the
/// response completes normally, so the client sees a clean end and reconnects with Last-Event-ID instead of a reset connection.
/// Every other response is left alone to finish within the grace period.
/// </summary>
public sealed class StreamDrainMiddleware(RequestDelegate next, ShutdownDrain drain, GatewaySettings settings)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var lifetime = context.Features.Get<IHttpRequestLifetimeFeature>();
        var body = context.Features.Get<IHttpResponseBodyFeature>();
        if (lifetime is null || body is null)
        {
            await next(context);
            return;
        }

        using var upstream = CancellationTokenSource.CreateLinkedTokenSource(lifetime.RequestAborted);
        var stream = new DrainableStream(context, body.Stream, upstream, settings.FrameBoundaryWait);
        var gentle = new GentleLifetime(lifetime, upstream, stream);
        context.Features.Set<IHttpRequestLifetimeFeature>(gentle);
        if (context.Features.Get<IHttpResetFeature>() is { } reset)
        {
            context.Features.Set<IHttpResetFeature>(new GentleReset(reset, stream));
        }

        context.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(stream, body));
        using var registration = drain.StreamsClosing.Register(() => _ = stream.RequestCloseAsync());
        try
        {
            await next(context);
        }
        finally
        {
            context.Features.Set(body);
            context.Features.Set(lifetime);
        }
    }

    private sealed class GentleLifetime(IHttpRequestLifetimeFeature inner, CancellationTokenSource upstream, DrainableStream stream) : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted
        {
            get => upstream.Token;
            set { }
        }

        public void Abort()
        {
            if (!stream.ClosedByDrain)
            {
                inner.Abort();
            }
        }
    }

    private sealed class GentleReset(IHttpResetFeature inner, DrainableStream stream) : IHttpResetFeature
    {
        public void Reset(int errorCode)
        {
            if (!stream.ClosedByDrain)
            {
                inner.Reset(errorCode);
            }
        }
    }
}

internal sealed class DrainableStream(HttpContext context, Stream inner, CancellationTokenSource upstream, TimeSpan boundaryWait) : Stream
{
    private static readonly byte[] EndFrame = Encoding.UTF8.GetBytes(ServerSentEvents.Format(new SseFrame(null, ServerSentEvents.EndEvent, ServerSentEvents.EndData(ServerSentEvents.DrainingReason))));
    private readonly SemaphoreSlim _gate = new(1, 1);
    private byte _last;
    private byte _beforeLast;
    private long _written;
    private bool _closeRequested;
    private volatile bool _closed;

    public bool ClosedByDrain => _closed;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    private bool AtFrameBoundary => _written == 0 || (_last == (byte)'\n' && _beforeLast == (byte)'\n');

    private bool IsEventStream =>
        context.Response.HasStarted && context.Response.ContentType?.StartsWith(ServerSentEvents.ContentType, StringComparison.OrdinalIgnoreCase) == true;

    public async Task RequestCloseAsync()
    {
        try
        {
            await _gate.WaitAsync();
            try
            {
                if (_closed || !IsEventStream)
                {
                    return;
                }

                _closeRequested = true;
                if (AtFrameBoundary)
                {
                    await CloseAsync();
                    return;
                }
            }
            finally
            {
                _gate.Release();
            }

            await Task.Delay(boundaryWait);
            if (!_closed)
            {
                await upstream.CancelAsync();
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_closed)
            {
                return;
            }

            await inner.WriteAsync(buffer, cancellationToken);
            Track(buffer.Span);
            if (_closeRequested && AtFrameBoundary)
            {
                await CloseAsync();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count).GetAwaiter().GetResult();

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_closed)
            {
                await inner.FlushAsync(cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public override void Flush() => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _gate.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Track(ReadOnlySpan<byte> written)
    {
        if (written.Length == 0)
        {
            return;
        }

        _beforeLast = written.Length >= 2 ? written[^2] : _last;
        _last = written[^1];
        _written += written.Length;
    }

    private async Task CloseAsync()
    {
        _closed = true;
        try
        {
            await inner.WriteAsync(EndFrame, CancellationToken.None);
            await inner.FlushAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }

        await upstream.CancelAsync();
    }
}
