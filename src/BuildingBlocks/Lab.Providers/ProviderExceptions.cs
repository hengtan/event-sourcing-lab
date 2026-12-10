namespace Lab.Providers;

/// <summary>The provider refused for good: a bad token, a declined card, a key reused with different data. Retrying the same request cannot help.</summary>
public sealed class ProviderRejectedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>The provider could not be reached or answered 5xx. The request may or may not have been processed, so it must be retried with the same reference.</summary>
public sealed class ProviderUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
