namespace Lab.Providers;

/// <summary>The provider refused for good: a bad token, a declined card, a key reused with different data. Retrying the same request cannot help.</summary>
public sealed class ProviderRejectedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>The provider could not be reached or answered 5xx. The request may or may not have been processed, so it must be retried with the same reference.</summary>
public sealed class ProviderUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The provider answered, but not with an outcome we can trust: a body that does not parse, a field that is missing, a status we do not know,
/// or a payment that is not the one we asked for. It is never mapped to success or to failure: the caller keeps the case open for a person.
/// </summary>
public sealed class ProviderOutcomeUnknownException : Exception
{
    public ProviderOutcomeUnknownException(string provider, string reason, string message, Exception? inner = null)
        : base(message, inner)
    {
        Provider = provider;
        Reason = reason;
        Lab.SharedKernel.LabMetrics.ExternalOutcomeUnknown(provider, reason);
    }

    public string Provider { get; }

    public string Reason { get; }
}
