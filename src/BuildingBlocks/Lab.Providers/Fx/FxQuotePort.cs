using Lab.SharedKernel;

namespace Lab.Providers.Fx;

/// <summary>
/// A rate from one provider for one currency pair. The rate is an integer scaled by <see cref="FxRate.Scale"/>, so 5.4321 BRL per USD is 5_432_100.
/// Neither the rate nor any amount derived from it ever goes through a double.
/// </summary>
public sealed record FxQuote(string Provider, string From, string To, long RateMicros, DateTimeOffset QuotedAt);

public interface IFxQuoteProvider
{
    string Name { get; }

    Task<FxQuote> QuoteAsync(string from, string to, CancellationToken ct);
}

public static class FxRate
{
    public const long Scale = 1_000_000;

    /// <summary>
    /// Converts an amount in the minor unit of <paramref name="from"/> into the minor unit of <paramref name="to"/> at a scaled rate, rounding toward zero.
    /// Returns null when the result does not fit in a long.
    /// </summary>
    public static long? Convert(long amountMinor, Currency from, Currency to, long rateMicros)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (amountMinor < 0 || rateMicros <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amountMinor), "The amount must be zero or positive and the rate positive.");
        }

        var numerator = (Int128)amountMinor * rateMicros * to.MinorPerMajor;
        var denominator = (Int128)from.MinorPerMajor * Scale;
        var converted = numerator / denominator;
        return converted > long.MaxValue ? null : (long)converted;
    }
}
