namespace Lab.SharedKernel;

public sealed class IdempotencyScope : IDisposable
{
    public const string ReplayedHeader = "Idempotency-Replayed";

    private static readonly AsyncLocal<IdempotencyScope?> Active = new();

    private readonly IdempotencyScope? _previous;

    private IdempotencyScope()
    {
        _previous = Active.Value;
        Active.Value = this;
    }

    public bool Replayed { get; private set; }

    /// <summary>
    /// The tenant and the caller whose keys this request uses, so the same Idempotency-Key sent by two tenants, or by two customers of one
    /// tenant, names two different writes. Null outside a request, where keys keep the scope they always had.
    /// </summary>
    public string? Owner { get; private set; }

    public static string? CurrentOwner => Active.Value?.Owner;

    public static IdempotencyScope Begin() => new();

    public static void OwnedBy(string tenant, string caller)
    {
        if (Active.Value is { } scope)
        {
            scope.Owner = $"{Uri.EscapeDataString(tenant)}/{Uri.EscapeDataString(caller)}";
        }
    }

    public static void MarkReplayed()
    {
        if (Active.Value is { } scope)
        {
            scope.Replayed = true;
        }
    }

    public void Dispose() => Active.Value = _previous;
}
