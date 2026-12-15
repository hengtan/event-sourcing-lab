namespace Lab.Transfers.Contracts;

/// <summary>
/// The best rate among the FX providers asked at the same time for this quote. Amounts are integers in the minor unit of each currency,
/// and RateMicros is the rate multiplied by 1,000,000. Providers lists every provider with how it answered: quoted, timed_out, failed or not_quoted.
/// </summary>
public sealed record FxQuoteResponse(
    string From, string To, long AmountMinor, long ConvertedMinor, long RateMicros, string Provider, DateTimeOffset QuotedAt, long ElapsedMs,
    IReadOnlyList<FxProviderOutcomeResponse> Providers);

public sealed record FxProviderOutcomeResponse(string Provider, string Status, long? RateMicros, long ElapsedMs);
