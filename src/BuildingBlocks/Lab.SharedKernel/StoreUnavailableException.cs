namespace Lab.SharedKernel;

/// <summary>
/// The store stopped answering a read, so the request stopped before it finished. A read changes nothing, so this says nothing about a write:
/// a write whose own outcome is unknown surfaces as <see cref="StoreOutcomeUnknownException"/> instead. The HTTP edge answers it as a 503
/// with Retry-After and the title <see cref="Code"/>. See docs/FALHA-FECHADA.md.
/// </summary>
public sealed class StoreUnavailableException(string message, Exception? innerException = null) : Exception(message, innerException)
{
    public const string Code = "store.unavailable";
}
