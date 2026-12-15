namespace Lab.SharedKernel;

/// <summary>
/// The store stopped answering before the request learned how it ended, so a write may or may not have taken effect. Every write that moves
/// money is idempotent, so the caller repeats it with the same Idempotency-Key and the repeat finds out. The HTTP edge answers it as a 503
/// with Retry-After and the title <see cref="Code"/>. See docs/CONTA-QUENTE.md.
/// </summary>
public class StoreOutcomeUnknownException(string message, Exception? innerException = null) : Exception(message, innerException)
{
    public const string Code = "store.outcome_unknown";
}
