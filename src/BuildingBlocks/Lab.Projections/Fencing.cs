namespace Lab.Projections;

/// <summary>
/// The fencing token of the leadership term the current flow runs under. Checkpoint stores read it on every write: a write that carries a
/// token lower than the one already stored with the checkpoint is refused, so a leader that lost its lease while paused cannot move a
/// checkpoint the next leader already owns. A flow without a token writes as before and leaves the stored token untouched.
/// </summary>
public static class ProjectionFence
{
    private static readonly AsyncLocal<long?> Token = new();

    public static long? Current => Token.Value;

    public static Scope Enter(long? token)
    {
        var previous = Token.Value;
        Token.Value = token;
        return new Scope(previous);
    }

    public readonly struct Scope(long? previous) : IDisposable
    {
        public void Dispose() => Token.Value = previous;
    }
}

/// <summary>A write carried a fencing token older than the one the checkpoint already holds: a newer leader owns this projection.</summary>
public sealed class FencedWriteRejectedException : Exception
{
    public FencedWriteRejectedException()
    {
    }

    public FencedWriteRejectedException(string message) : base(message)
    {
    }

    public FencedWriteRejectedException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public FencedWriteRejectedException(string checkpoint, long token)
        : base($"Checkpoint '{checkpoint}' is fenced above token {token}; a newer leader owns it.")
    {
        Checkpoint = checkpoint;
        Token = token;
    }

    public string Checkpoint { get; } = string.Empty;

    public long Token { get; }
}

/// <summary>The projection host on this replica is not the leader, so it does not reset or replay anything.</summary>
public sealed class NotLeaderException : Exception
{
    public NotLeaderException()
    {
    }

    public NotLeaderException(string message) : base(message)
    {
    }

    public NotLeaderException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
