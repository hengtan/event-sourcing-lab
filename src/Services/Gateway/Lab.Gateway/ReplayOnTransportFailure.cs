using Lab.Web;
using Microsoft.AspNetCore.WebUtilities;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Model;

namespace Lab.Gateway;

/// <summary>
/// Sends a request again, to a replica not tried yet, when the replica could not be reached or dropped the connection before
/// answering. Only requests that are safe to repeat qualify: GET, HEAD and OPTIONS, and writes that carry an Idempotency-Key with a
/// body small enough to buffer, since the service answers a repeated key with the first result. Nothing is repeated once a byte of
/// the response reached the client.
/// </summary>
public sealed class ReplayOnTransportFailure(RequestDelegate next, GatewaySettings settings)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var replayable = await PrepareAsync(context);
        var tried = new HashSet<DestinationState>();
        var feature = context.GetReverseProxyFeature();
        for (var attempt = 1; ; attempt++)
        {
            await next(context);
            if (!replayable || attempt >= settings.MaxAttempts || context.Response.HasStarted || context.RequestAborted.IsCancellationRequested
                || context.Features.Get<IForwarderErrorFeature>()?.Error is not ForwarderError.Request)
            {
                return;
            }

            if (feature.ProxiedDestination is { } failed)
            {
                tried.Add(failed);
            }

            var remaining = context.GetRouteModel().Cluster!.DestinationsState.AvailableDestinations.Where(d => !tried.Contains(d)).ToArray();
            if (remaining.Length == 0)
            {
                return;
            }

            context.Features.Set<IForwarderErrorFeature>(null);
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status200OK;
            if (context.Request.Body.CanSeek)
            {
                context.Request.Body.Position = 0;
            }

            feature.AvailableDestinations = remaining;
            feature.ProxiedDestination = null;
        }
    }

    private async Task<bool> PrepareAsync(HttpContext context)
    {
        var method = context.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))
        {
            return true;
        }

        if (!context.Request.Headers.ContainsKey(LabWebExtensions.IdempotencyKeyHeader))
        {
            return false;
        }

        var length = context.Request.ContentLength;
        if (length is null || length > settings.MaxReplayableBodyBytes)
        {
            return false;
        }

        context.Request.EnableBuffering(bufferThreshold: (int)Math.Min(settings.MaxReplayableBodyBytes, int.MaxValue), bufferLimit: settings.MaxReplayableBodyBytes);
        await context.Request.Body.DrainAsync(context.RequestAborted);
        context.Request.Body.Position = 0;
        return true;
    }
}
