using System.Globalization;

namespace Lab.LegacyMonolith;

/// <summary>
/// How the legacy system writes values in its tables: amounts as unsigned text with a decimal comma and two places ("1234,56"),
/// timestamps as Brasilia wall-clock text ("15/12/2026 10:00:00", fixed UTC-3) and account numbers padded to ten digits.
/// Arithmetic runs on long cents parsed from that text, never on floating point.
/// </summary>
public static class LegacyFormats
{
    public const string DateFormat = "dd/MM/yyyy HH:mm:ss";
    public static readonly TimeSpan Brasilia = TimeSpan.FromHours(-3);

    public static string Amount(long cents)
    {
        if (cents < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(cents), "Legacy amounts are unsigned; the movement type carries the sign.");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{cents / 100},{cents % 100:D2}");
    }

    public static long ParseAmount(string text)
    {
        var comma = text.IndexOf(',', StringComparison.Ordinal);
        if (comma <= 0 || text.Length - comma - 1 != 2
            || !long.TryParse(text.AsSpan(0, comma), NumberStyles.None, CultureInfo.InvariantCulture, out var units)
            || !long.TryParse(text.AsSpan(comma + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var fraction))
        {
            throw new FormatException("Not a legacy amount.");
        }

        return checked(units * 100 + fraction);
    }

    public static string Timestamp(DateTimeOffset instant) =>
        instant.ToOffset(Brasilia).ToString(DateFormat, CultureInfo.InvariantCulture);

    public static string AccountNumber(string publicId) => publicId.PadLeft(10, '0');

    public static string PublicAccountId(string nrConta)
    {
        var trimmed = nrConta.TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }
}
