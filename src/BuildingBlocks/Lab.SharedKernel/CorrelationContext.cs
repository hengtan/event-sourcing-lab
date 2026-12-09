namespace Lab.SharedKernel;

/// <summary>
/// The id that ties one business request to everything it causes: HTTP calls, events, outbox rows, Kafka messages and saga steps.
/// It flows with the async call chain, so code that stages an event or calls another service never has to pass it by hand.
/// </summary>
public static class CorrelationContext
{
    public const string HttpHeader = "X-Correlation-Id";

    private static readonly AsyncLocal<string?> Holder = new();

    public static string? Current => Holder.Value;

    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>Makes the id current until the returned scope is disposed, then restores the previous one.</summary>
    public static IDisposable Begin(string? id)
    {
        var previous = Holder.Value;
        Holder.Value = id;
        return new Scope(previous);
    }

    private sealed class Scope(string? previous) : IDisposable
    {
        public void Dispose() => Holder.Value = previous;
    }
}
