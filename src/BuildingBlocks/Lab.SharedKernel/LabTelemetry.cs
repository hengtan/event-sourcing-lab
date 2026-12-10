using System.Diagnostics;

namespace Lab.SharedKernel;

/// <summary>
/// The single source every lab span comes from, so one registration exports them all and a span never depends on a service name.
/// </summary>
public static class LabTelemetry
{
    public const string SourceName = "Lab";

    public static readonly ActivitySource Source = new(SourceName);

    /// <summary>Adds business attributes to the span running now. Never pass personal data here.</summary>
    public static void Tags(params (string Key, object? Value)[] tags)
    {
        var span = Activity.Current;
        if (span is null)
        {
            return;
        }

        foreach (var (key, value) in tags)
        {
            span.SetTag(key, value);
        }
    }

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
