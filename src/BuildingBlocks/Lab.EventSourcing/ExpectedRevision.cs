namespace Lab.EventSourcing;

public enum ExpectedRevisionKind { Any, NoStream, At }

public readonly record struct ExpectedRevision(ExpectedRevisionKind Kind, long Value = -1)
{
    public static readonly ExpectedRevision Any = new(ExpectedRevisionKind.Any);
    public static readonly ExpectedRevision NoStream = new(ExpectedRevisionKind.NoStream);

    public static ExpectedRevision At(long revision) => new(ExpectedRevisionKind.At, revision);

    public bool IsSatisfiedBy(long currentRevision) => Kind switch
    {
        ExpectedRevisionKind.Any => true,
        ExpectedRevisionKind.NoStream => currentRevision == -1,
        _ => currentRevision == Value,
    };
}
