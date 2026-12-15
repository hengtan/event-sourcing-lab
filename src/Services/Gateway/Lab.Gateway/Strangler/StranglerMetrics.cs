using System.Diagnostics.Metrics;
using Lab.SharedKernel;

namespace Lab.Gateway.Strangler;

public static class StranglerMetrics
{
    public const string Routed = "lab.strangler.routed";
    public const string Parity = "lab.strangler.parity";
    public const string ConfigRejected = "lab.strangler.config_rejected";

    private static readonly Counter<long> RoutedCounter = LabMetrics.Meter.CreateCounter<long>(Routed, description: "Requests on a strangled route, by seam, stage and the side that answered.");
    private static readonly Counter<long> ParityCounter = LabMetrics.Meter.CreateCounter<long>(Parity, description: "Shadow comparisons, by seam, route, primary side and outcome (match, mismatch, error, skipped).");
    private static readonly Counter<long> RejectedCounter = LabMetrics.Meter.CreateCounter<long>(ConfigRejected, description: "Strangler configuration reloads refused by validation; the previous plan stays in force.");

    public static void Route(SeamPlan seam, Target target) =>
        RoutedCounter.Add(1, new("seam", seam.Name), new("stage", seam.Rollback ? "rollback" : Lower(seam.Stage)), new("target", Lower(target)));

    public static void Compared(SeamPlan seam, RoutePlan route, Target primary, string outcome) =>
        ParityCounter.Add(1, new("seam", seam.Name), new("route", $"{route.Method} {route.Template}"), new("primary", Lower(primary)), new("outcome", outcome));

    public static void Rejected() => RejectedCounter.Add(1);

    private static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
}
