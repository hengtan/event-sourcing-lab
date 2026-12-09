using System.Diagnostics;

namespace Lab.SharedKernel;

/// <summary>
/// The single source every lab span comes from, so one registration exports them all and a span never depends on a service name.
/// </summary>
public static class LabTelemetry
{
    public const string SourceName = "Lab";

    public static readonly ActivitySource Source = new(SourceName);

    /// <summary>Starts a span as a child of an upstream context carried as a W3C traceparent, or of the current one when it is absent or malformed.</summary>
    public static Activity? Start(string name, ActivityKind kind, string? traceParent)
    {
        if (traceParent is not null && ActivityContext.TryParse(traceParent, null, out var parent))
        {
            return Source.StartActivity(name, kind, parent);
        }

        return Source.StartActivity(name, kind);
    }
}
