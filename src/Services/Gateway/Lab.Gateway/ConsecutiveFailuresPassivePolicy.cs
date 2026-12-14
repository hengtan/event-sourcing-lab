using System.Globalization;
using System.Runtime.CompilerServices;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Health;
using Yarp.ReverseProxy.Model;

namespace Lab.Gateway;

/// <summary>
/// Ejects a replica after N transport failures in a row (metadata PassiveConsecutiveFailures.Threshold, default 3) and keeps it out
/// for the cluster's passive ReactivationPeriod. Only failures to talk to the replica count: a 4xx or 5xx answer is the service
/// speaking, and a client that went away says nothing about the replica.
/// </summary>
public sealed class ConsecutiveFailuresPassivePolicy(IDestinationHealthUpdater updater) : IPassiveHealthCheckPolicy
{
    public const string PolicyName = "ConsecutiveFailures";
    public const string ThresholdKey = "PassiveConsecutiveFailures.Threshold";
    private const int DefaultThreshold = 3;
    private static readonly TimeSpan DefaultReactivation = TimeSpan.FromSeconds(30);

    private readonly ConditionalWeakTable<DestinationState, Counter> _counters = [];

    public string Name => PolicyName;

    public void RequestProxied(HttpContext context, ClusterState cluster, DestinationState destination)
    {
        var counter = _counters.GetOrCreateValue(destination);
        var reactivation = cluster.Model.Config.HealthCheck?.Passive?.ReactivationPeriod ?? DefaultReactivation;
        if (!IsTransportFailure(context))
        {
            Interlocked.Exchange(ref counter.Failures, 0);
            if (destination.Health.Passive == DestinationHealth.Unhealthy)
            {
                return;
            }

            updater.SetPassive(cluster, destination, DestinationHealth.Healthy, reactivation);
            return;
        }

        if (Interlocked.Increment(ref counter.Failures) >= Threshold(cluster))
        {
            Interlocked.Exchange(ref counter.Failures, 0);
            updater.SetPassive(cluster, destination, DestinationHealth.Unhealthy, reactivation);
        }
    }

    public static bool IsTransportFailure(HttpContext context)
    {
        if (context.Features.Get<IForwarderErrorFeature>() is not { } error || context.RequestAborted.IsCancellationRequested)
        {
            return false;
        }

        return error.Error is ForwarderError.Request or ForwarderError.RequestTimedOut or ForwarderError.RequestBodyDestination
            or ForwarderError.ResponseBodyDestination or ForwarderError.UpgradeRequestDestination or ForwarderError.UpgradeResponseDestination;
    }

    private static int Threshold(ClusterState cluster) =>
        cluster.Model.Config.Metadata?.TryGetValue(ThresholdKey, out var raw) == true
        && int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : DefaultThreshold;

    private sealed class Counter
    {
        public int Failures;
    }
}
