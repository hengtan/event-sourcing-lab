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

    public static IdempotencyScope Begin() => new();

    public static void MarkReplayed()
    {
        if (Active.Value is { } scope)
        {
            scope.Replayed = true;
        }
    }

    public void Dispose() => Active.Value = _previous;
}
