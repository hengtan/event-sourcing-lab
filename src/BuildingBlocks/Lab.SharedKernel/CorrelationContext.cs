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

    public const int MaxIdLength = 64;

    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// An id that arrives from outside ends up in a response header, logs, events and outbox rows, so only a short run of
    /// letters, digits and . _ : - is trusted. Anything else (control characters, spaces, a huge value) is replaced by a new id.
    /// </summary>
    public static string Accept(string? sent) => IsValid(sent) ? sent! : NewId();

    public static bool IsValid(string? id) =>
        id is { Length: > 0 and <= MaxIdLength } && id.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '_' or ':' or '-');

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
