namespace Lab.SharedKernel;

/// <summary>
/// The tenant a unit of work runs for. Like the correlation id it flows with the async call chain, so a saga step that calls another service
/// signs its request for the right tenant without every method having to carry it.
/// </summary>
public static class TenantContext
{
    public const string Default = "default";

    private static readonly AsyncLocal<string?> Holder = new();

    public static string? Current => Holder.Value;

    public static IDisposable Begin(string? tenantId)
    {
        var previous = Holder.Value;
        Holder.Value = tenantId;
        return new Scope(previous);
    }

    private sealed class Scope(string? previous) : IDisposable
    {
        public void Dispose() => Holder.Value = previous;
    }
}
