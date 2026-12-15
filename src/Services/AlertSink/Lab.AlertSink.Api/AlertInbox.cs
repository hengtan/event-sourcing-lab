using System.Collections.Concurrent;

namespace Lab.AlertSink.Api;

public sealed record ReceivedAlert(
    DateTimeOffset At, string Route, string Status, string Name, string? Job, string? Severity, string? Summary,
    int Delivery = 0, string? Receiver = null, string? GroupKey = null);

public sealed class AlertInbox
{
    private readonly ConcurrentQueue<ReceivedAlert> _alerts = new();
    private int _deliveries;

    public void Add(ReceivedAlert alert) => _alerts.Enqueue(alert);

    /// <summary>Each webhook call Alertmanager makes is one delivery, so alerts grouped together share a number.</summary>
    public int NextDelivery() => Interlocked.Increment(ref _deliveries);

    public IReadOnlyList<ReceivedAlert> All() => [.. _alerts];

    public void Clear() => _alerts.Clear();
}
