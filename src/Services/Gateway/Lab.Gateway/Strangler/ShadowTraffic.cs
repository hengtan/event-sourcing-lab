using Yarp.ReverseProxy;

namespace Lab.Gateway.Strangler;

public sealed record ShadowRequest(string Method, string PathAndQuery, IReadOnlyList<KeyValuePair<string, string[]>> Headers);

/// <summary>
/// Sends the shadow copy of a safe request to the other side and compares the two answers off the request path: the client already
/// has its response, and a slow or broken shadow only shows up in the parity counter and the log.
/// </summary>
public sealed class ShadowTraffic(IHttpClientFactory clients, IProxyStateLookup proxy, IHostApplicationLifetime lifetime, ILogger<ShadowTraffic> logger)
{
    public const string ClientName = "strangler-shadow";
    public const string ShadowHeader = "X-Strangler-Shadow";

    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Transfer-Encoding", "Upgrade", "TE", "Trailer", "Proxy-Connection", "Proxy-Authorization",
        "Content-Length", "Content-Type", StranglerFacade.TargetHeader, ShadowHeader,
    };

    public static ShadowRequest Snapshot(HttpRequest request) =>
        new(request.Method, request.Path + request.QueryString,
            request.Headers.Where(h => !Skipped.Contains(h.Key)).Select(h => new KeyValuePair<string, string[]>(h.Key, h.Value.ToArray()!)).ToList());

    public async Task<CapturedResponse?> SendAsync(ShadowRequest request, string cluster, StranglerPlan plan)
    {
        if (!proxy.TryGetCluster(cluster, out var state) || state.DestinationsState.AvailableDestinations is not { Count: > 0 } destinations)
        {
            return null;
        }

        var destination = destinations[Random.Shared.Next(destinations.Count)];
        var target = new Uri(new Uri(destination.Model.Config.Address.TrimEnd('/') + "/"), request.PathAndQuery.TrimStart('/'));
        using var message = new HttpRequestMessage(new HttpMethod(request.Method), target);
        foreach (var (name, values) in request.Headers)
        {
            message.Headers.TryAddWithoutValidation(name, values);
        }

        message.Headers.TryAddWithoutValidation(ShadowHeader, "true");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        timeout.CancelAfter(plan.ShadowTimeout);
        using var response = await clients.CreateClient(ClientName).SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var copy = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(buffer, timeout.Token)) > 0)
        {
            if (copy.Length + read > plan.MaxCompareBytes)
            {
                return new CapturedResponse((int)response.StatusCode, ReadOnlyMemory<byte>.Empty, true);
            }

            copy.Write(buffer, 0, read);
        }

        return new CapturedResponse((int)response.StatusCode, copy.ToArray(), false);
    }

    public async Task CompareAsync(SeamPlan seam, RoutePlan route, Target primarySide, CapturedResponse primary, Task<CapturedResponse?> shadowCall)
    {
        try
        {
            var shadow = await shadowCall;
            if (shadow is null)
            {
                StranglerMetrics.Compared(seam, route, primarySide, "error");
                logger.LogWarning("Shadow for {Seam} {Route} found no available destination", seam.Name, route.Template);
                return;
            }

            if (primary.TooLarge || shadow.TooLarge)
            {
                StranglerMetrics.Compared(seam, route, primarySide, "skipped");
                return;
            }

            var report = ParityComparer.Compare(primary.Status, primary.Body, shadow.Status, shadow.Body, seam.IgnoreFields);
            StranglerMetrics.Compared(seam, route, primarySide, report.Match ? "match" : "mismatch");
            if (!report.Match)
            {
                logger.LogWarning(
                    "Parity mismatch on {Seam} {Method} {Route}, primary {Primary}: {Differences}",
                    seam.Name, route.Method, route.Template, primarySide, string.Join(", ", report.Differences));
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            StranglerMetrics.Compared(seam, route, primarySide, "error");
            logger.LogWarning("Shadow for {Seam} {Route} failed: {Error}", seam.Name, route.Template, e.GetType().Name);
        }
    }
}
