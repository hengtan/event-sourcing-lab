using System.Collections.Concurrent;

namespace Lab.AlertSink.Api;

public sealed record ReceivedAlert(DateTimeOffset At, string Route, string Status, string Name, string? Job, string? Severity, string? Summary);

public sealed class AlertInbox
{
    private readonly ConcurrentQueue<ReceivedAlert> _alerts = new();

    public void Add(ReceivedAlert alert) => _alerts.Enqueue(alert);

    public IReadOnlyList<ReceivedAlert> All() => [.. _alerts];

    public void Clear() => _alerts.Clear();
}
