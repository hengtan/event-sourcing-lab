namespace Lab.Ledger.Application;

/// <summary>
/// The named places in the ledger's write path where a test can stop a command for good (a crash) or hold it while another command runs
/// (an interleaving). They sit exactly where the book and the event stream can disagree, so each one is a state the recovery has to handle.
/// </summary>
public enum LedgerFaultPoint
{
    /// <summary>The journal is committed in the book and nothing else has happened yet.</summary>
    AfterJournalPost,

    /// <summary>The decision is made (and its journal, if any, is in the book); the event is about to be appended.</summary>
    BeforeEventAppend,

    /// <summary>The event is in the stream and the command has not answered yet.</summary>
    AfterEventAppend,

    /// <summary>The expiry worker found a hold that is due and has not closed it yet.</summary>
    ExpiryBeforeClose,
}

/// <summary>
/// A seam for tests only. Production code reaches every <see cref="LedgerFaultPoint"/> through <see cref="NoFaultPoint"/>, which returns at
/// once without allocating, and an architecture test fails when any assembly outside the tests implements this interface. See docs/LEDGER.md.
/// </summary>
public interface IFaultPoint
{
    ValueTask ReachAsync(LedgerFaultPoint point, Guid aggregateId, CancellationToken ct);
}

/// <summary>The only implementation production code has: every point is a no-op.</summary>
public sealed class NoFaultPoint : IFaultPoint
{
    public static readonly NoFaultPoint Instance = new();

    private NoFaultPoint()
    {
    }

    public ValueTask ReachAsync(LedgerFaultPoint point, Guid aggregateId, CancellationToken ct) => ValueTask.CompletedTask;
}
