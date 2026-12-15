using System.Globalization;

namespace Lab.SharedKernel;

public static class MoneyErrors
{
    public static readonly Error UnknownCurrency = Error.Validation("money.unknown_currency", "Currency must be a supported ISO 4217 code.");
    public static readonly Error TooManyDecimals = Error.Validation("money.too_many_decimals", "The amount has more decimal places than the currency allows.");
    public static readonly Error OutOfRange = Error.Validation("money.out_of_range", "The amount is too large to be represented.");
    public static readonly Error InvalidFormat = Error.Validation("money.invalid_format", "The amount must look like 1234.56, with an optional leading minus and no thousands separator.");
}

public sealed class CurrencyMismatchException(Currency left, Currency right)
    : InvalidOperationException($"Cannot combine {left.Code} with {right.Code}.");

/// <summary>
/// An amount in minor units (cents, pence, yen) of one currency. Arithmetic is checked: it throws on overflow and when two currencies meet.
/// Conversions from the outside (decimal major units, text) return a <see cref="Result"/> and never round unless a rounding mode is asked for.
/// </summary>
public sealed record Money : IComparable<Money>
{
    private Money(long minor, Currency currency)
    {
        Minor = minor;
        Currency = currency;
    }

    public long Minor { get; }

    public Currency Currency { get; }

    public bool IsZero => Minor == 0;

    public bool IsPositive => Minor > 0;

    public bool IsNegative => Minor < 0;

    public static Money Of(long minor, Currency currency) => new(minor, currency ?? throw new ArgumentNullException(nameof(currency)));

    public static Money Zero(Currency currency) => Of(0, currency);

    public static Result<Money> FromMajor(decimal major, string? currencyCode) =>
        Currency.TryFrom(currencyCode, out var currency) ? FromMajor(major, currency) : MoneyErrors.UnknownCurrency;

    /// <summary>Exact conversion: an amount with more significant decimals than the currency's exponent is refused, never rounded.</summary>
    public static Result<Money> FromMajor(decimal major, Currency currency)
    {
        var scaled = Scale(major, currency, out var overflow);
        if (overflow)
        {
            return MoneyErrors.OutOfRange;
        }

        if (scaled != decimal.Truncate(scaled))
        {
            return MoneyErrors.TooManyDecimals;
        }

        return ToLong(scaled, currency);
    }

    public static Result<Money> FromMajor(decimal major, Currency currency, MidpointRounding rounding)
    {
        var scaled = Scale(major, currency, out var overflow);
        return overflow ? MoneyErrors.OutOfRange : ToLong(decimal.Round(scaled, 0, rounding), currency);
    }

    /// <summary>Invariant text such as "1234.56" or "-0.5". No sign other than a leading minus, no exponent, no separators, no whitespace.</summary>
    public static Result<Money> Parse(string? text, Currency currency)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 64)
        {
            return MoneyErrors.InvalidFormat;
        }

        var negative = text[0] == '-';
        var body = negative ? text.AsSpan(1) : text.AsSpan();
        var dot = body.IndexOf('.');
        var whole = dot < 0 ? body : body[..dot];
        var fraction = dot < 0 ? [] : body[(dot + 1)..];
        if (whole.IsEmpty || (dot >= 0 && fraction.IsEmpty) || !AllDigits(whole) || !AllDigits(fraction))
        {
            return MoneyErrors.InvalidFormat;
        }

        var significant = fraction.TrimEnd('0');
        if (significant.Length > currency.Exponent)
        {
            return MoneyErrors.TooManyDecimals;
        }

        var trimmedWhole = whole.TrimStart('0');
        if (trimmedWhole.Length > 19)
        {
            return MoneyErrors.OutOfRange;
        }

        Int128 minor = trimmedWhole.IsEmpty ? 0 : Int128.Parse(trimmedWhole, NumberStyles.None, CultureInfo.InvariantCulture);
        minor *= currency.MinorPerMajor;
        if (!significant.IsEmpty)
        {
            minor += Int128.Parse(significant, NumberStyles.None, CultureInfo.InvariantCulture) * Pow10(currency.Exponent - significant.Length);
        }

        if (negative)
        {
            minor = -minor;
        }

        return minor < long.MinValue || minor > long.MaxValue ? MoneyErrors.OutOfRange : Of((long)minor, currency);
    }

    public static Money Sum(IEnumerable<Money> amounts, Currency currency) =>
        amounts.Aggregate(Zero(currency), (total, next) => total + next);

    /// <summary>The exact amount in major units, written with the currency's number of decimals: 1050 BRL minor is 10.50, never 10.5.</summary>
    public decimal ToMajor()
    {
        var magnitude = Minor < 0 ? (ulong)(-(Minor + 1)) + 1 : (ulong)Minor;
        return new decimal((int)(uint)magnitude, (int)(uint)(magnitude >> 32), 0, Minor < 0, (byte)Currency.Exponent);
    }

    /// <summary>Invariant text with exactly the currency's number of decimals: "1234.50" for BRL, "1234" for JPY.</summary>
    public string Format() => ToMajor().ToString(Currency.Exponent == 0 ? "0" : "0." + new string('0', Currency.Exponent), CultureInfo.InvariantCulture);

    public override string ToString() => $"{Currency.Code} {Format()}";

    public Money Add(Money other) => Of(checked(Minor + Same(other).Minor), Currency);

    public Money Subtract(Money other) => Of(checked(Minor - Same(other).Minor), Currency);

    public Money Negate() => Of(checked(-Minor), Currency);

    public Money Multiply(long factor) => Of(checked(Minor * factor), Currency);

    public bool TryAdd(Money other, out Money sum)
    {
        var total = (Int128)Minor + Same(other).Minor;
        var fits = total >= long.MinValue && total <= long.MaxValue;
        sum = fits ? Of((long)total, Currency) : this;
        return fits;
    }

    /// <summary>The share of this amount given by basis points (1/100 of a percent), truncated toward zero. The intermediate product cannot overflow.</summary>
    public Money ApplyBasisPoints(long basisPoints) => Of(ApplyBasisPoints(Minor, basisPoints), Currency);

    public static long ApplyBasisPoints(long minor, long basisPoints) => checked((long)((Int128)minor * basisPoints / 10_000));

    public IReadOnlyList<Money> Allocate(int parts)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(parts, 1);
        return Allocate(Enumerable.Repeat(1L, parts).ToArray());
    }

    /// <summary>
    /// Splits the amount by ratios without losing or inventing a minor unit. Each part gets the floor of its exact share; the units left over go
    /// one each to the parts with the largest remainders, ties to the earlier part, so the same input always gives the same split.
    /// </summary>
    public IReadOnlyList<Money> Allocate(IReadOnlyList<long> ratios)
    {
        ArgumentNullException.ThrowIfNull(ratios);
        if (ratios.Count == 0 || ratios.Any(r => r < 0))
        {
            throw new ArgumentException("Ratios must be one or more non-negative numbers.", nameof(ratios));
        }

        Int128 total = 0;
        foreach (var ratio in ratios)
        {
            total += ratio;
        }

        if (total == 0)
        {
            throw new ArgumentException("At least one ratio must be positive.", nameof(ratios));
        }

        var sign = Minor < 0 ? -1 : 1;
        var amount = Int128.Abs(Minor);
        var shares = new Int128[ratios.Count];
        var remainders = new Int128[ratios.Count];
        Int128 given = 0;
        for (var i = 0; i < ratios.Count; i++)
        {
            var exact = amount * ratios[i];
            shares[i] = exact / total;
            remainders[i] = exact % total;
            given += shares[i];
        }

        var leftover = (int)(amount - given);
        foreach (var index in Enumerable.Range(0, ratios.Count).OrderByDescending(i => remainders[i]).ThenBy(i => i).Take(leftover))
        {
            shares[index] += 1;
        }

        return [.. shares.Select(s => Of((long)(s * sign), Currency))];
    }

    public int CompareTo(Money? other) => other is null ? 1 : Minor.CompareTo(Same(other).Minor);

    public static Money operator +(Money left, Money right) => left.Add(right);

    public static Money operator -(Money left, Money right) => left.Subtract(right);

    public static Money operator -(Money value) => value.Negate();

    public static Money operator *(Money left, long right) => left.Multiply(right);

    public static bool operator <(Money left, Money right) => left.CompareTo(right) < 0;

    public static bool operator >(Money left, Money right) => left.CompareTo(right) > 0;

    public static bool operator <=(Money left, Money right) => left.CompareTo(right) <= 0;

    public static bool operator >=(Money left, Money right) => left.CompareTo(right) >= 0;

    private Money Same(Money other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return other.Currency == Currency ? other : throw new CurrencyMismatchException(Currency, other.Currency);
    }

    private static decimal Scale(decimal major, Currency currency, out bool overflow)
    {
        overflow = false;
        try
        {
            return major * currency.MinorPerMajor;
        }
        catch (OverflowException)
        {
            overflow = true;
            return 0;
        }
    }

    private static Result<Money> ToLong(decimal scaled, Currency currency) =>
        scaled < long.MinValue || scaled > long.MaxValue ? MoneyErrors.OutOfRange : Of((long)scaled, currency);

    private static Int128 Pow10(int exponent)
    {
        Int128 value = 1;
        for (var i = 0; i < exponent; i++)
        {
            value *= 10;
        }

        return value;
    }

    private static bool AllDigits(ReadOnlySpan<char> value)
    {
        foreach (var c in value)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }
}
