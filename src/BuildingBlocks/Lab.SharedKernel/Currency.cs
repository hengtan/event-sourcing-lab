using System.Collections.Frozen;

namespace Lab.SharedKernel;

/// <summary>
/// An ISO 4217 currency and its exponent, the number of decimal places of its minor unit (BRL 2, JPY 0, KWD 3).
/// Only the codes listed here are supported: an amount in a currency whose exponent is unknown cannot be stored without guessing.
/// </summary>
public sealed record Currency
{
    private static readonly FrozenDictionary<string, Currency> Known = Build();

    private Currency(string code, int exponent)
    {
        Code = code;
        Exponent = exponent;
        MinorPerMajor = Pow10(exponent);
    }

    public string Code { get; }

    public int Exponent { get; }

    public long MinorPerMajor { get; }

    public static Currency BRL { get; } = From("BRL");
    public static Currency USD { get; } = From("USD");
    public static Currency EUR { get; } = From("EUR");
    public static Currency GBP { get; } = From("GBP");
    public static Currency JPY { get; } = From("JPY");

    public static IReadOnlyCollection<string> Codes => Known.Keys;

    public static bool TryFrom(string? code, out Currency currency)
    {
        if (code is not null && Known.TryGetValue(code, out var found))
        {
            currency = found;
            return true;
        }

        currency = null!;
        return false;
    }

    public static Result<Currency> Parse(string? code) =>
        TryFrom(code, out var currency) ? currency : MoneyErrors.UnknownCurrency;

    public static Currency From(string code) =>
        TryFrom(code, out var currency) ? currency : throw new ArgumentException($"'{code}' is not a supported ISO 4217 currency.", nameof(code));

    public override string ToString() => Code;

    private static long Pow10(int exponent)
    {
        var value = 1L;
        for (var i = 0; i < exponent; i++)
        {
            value *= 10;
        }

        return value;
    }

    private static FrozenDictionary<string, Currency> Build()
    {
        (int Exponent, string Codes)[] table =
        [
            (0, "CLP ISK JPY KRW PYG UGX VND XAF XOF"),
            (2, "AED ARS AUD BGN BOB BRL CAD CHF CNY COP CRC CZK DKK DOP EGP EUR GBP GTQ HKD HUF IDR ILS INR KES MAD MXN MYR NGN NOK NZD PEN PHP PKR PLN QAR RON SAR SEK SGD THB TRY TWD UAH USD UYU ZAR"),
            (3, "BHD JOD KWD OMR TND"),
            (4, "CLF"),
        ];

        return table
            .SelectMany(row => row.Codes.Split(' ').Select(code => new Currency(code, row.Exponent)))
            .ToFrozenDictionary(c => c.Code, StringComparer.Ordinal);
    }
}
