using System.Text.RegularExpressions;

namespace Lab.SharedKernel;

/// <summary>
/// The PCI scope rule (docs/ESCOPO-PCI.md): the platform takes no card number, security code or track data, so a free-text field that
/// carries one is rejected before it reaches a log, a span, an event or the outbox. A run of 13 to 19 digits, optionally split by single
/// spaces or hyphens, counts as a card number when it passes the Luhn check and starts with a prefix a card network issues. Track 1 and
/// track 2 layouts count on their own. The rejection never echoes the value.
/// A run glued to a letter or a digit is part of a longer token, not a card number, and GUIDs, W3C traceparent headers and the values of
/// trace, span and parent ids are set aside first: hexadecimal ids are full of decimal runs and would otherwise read as cards in a log.
/// The names a storage engine gives its tables (collection-0-&lt;number&gt; and index-1-&lt;number&gt; in the MongoDB log) are set aside
/// too, because their number is random at every start.
/// </summary>
public static partial class CardData
{
    public static readonly Error Rejected = Error.Validation(
        "card.data_rejected", "Card numbers and track data are not accepted here. Send a payment token, never the card itself.");

    [GeneratedRegex(@"(?<![0-9A-Za-z])\d(?:[ -]?\d){12,18}(?![0-9A-Za-z])", RegexOptions.CultureInvariant)]
    private static partial Regex DigitRun();

    [GeneratedRegex(@"(?<![0-9A-Za-z])\d{13,19}(?![0-9A-Za-z])", RegexOptions.CultureInvariant)]
    private static partial Regex PlainRun();

    [GeneratedRegex(
        @"[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}|[0-9a-f]{2}-[0-9a-f]{32}-[0-9a-f]{16}-[0-9a-f]{2}|(?i:(?:trace|span|parent)[_-]?id)[""']?\s*[:=]\s*[""']?[0-9A-Fa-f]+|(?<![0-9A-Za-z])(?:collection|index)-\d+--?\d+",
        RegexOptions.CultureInvariant)]
    private static partial Regex Identifiers();

    [GeneratedRegex(@"%B\d{13,19}\^|;\d{13,19}=\d{4}", RegexOptions.CultureInvariant)]
    private static partial Regex TrackData();

    public static bool Contains(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (TrackData().IsMatch(text))
        {
            return true;
        }

        var scanned = Identifiers().Replace(text, " ");
        return DigitRun().Matches(scanned).Concat(PlainRun().Matches(scanned))
            .Select(match => string.Concat(match.Value.Where(char.IsAsciiDigit)))
            .Any(digits => IssuedPrefix(digits) && Luhn(digits));
    }

    public static bool AnyIn(params string?[] texts) => texts.Any(Contains);

    public static bool Luhn(string digits)
    {
        var sum = 0;
        var doubled = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
            if (doubled)
            {
                d *= 2;
                if (d > 9)
                {
                    d -= 9;
                }
            }

            sum += d;
            doubled = !doubled;
        }

        return sum % 10 == 0;
    }

    /// <summary>
    /// The BIN heuristic: Visa (4), Mastercard (51 to 55 and 2221 to 2720), American Express (34, 37), Diners (300 to 305, 36, 38, 39),
    /// Discover (6011, 644 to 649, 65), JCB (3528 to 3589), UnionPay (62) and Maestro (50, 56 to 58).
    /// Maestro's 63 and 67 are left out on purpose: .NET ticks start with 63 and would read as card numbers in logs.
    /// </summary>
    public static bool IssuedPrefix(string digits)
    {
        if (digits.Length < 13 || digits.Length > 19)
        {
            return false;
        }

        var two = int.Parse(digits.AsSpan(0, 2), provider: System.Globalization.CultureInfo.InvariantCulture);
        var three = int.Parse(digits.AsSpan(0, 3), provider: System.Globalization.CultureInfo.InvariantCulture);
        var four = int.Parse(digits.AsSpan(0, 4), provider: System.Globalization.CultureInfo.InvariantCulture);
        return digits[0] == '4'
            || two is >= 51 and <= 55 || four is >= 2221 and <= 2720
            || two is 34 or 37
            || three is >= 300 and <= 305 || two is 36 or 38 or 39
            || four == 6011 || three is >= 644 and <= 649 || two == 65
            || four is >= 3528 and <= 3589
            || two == 62
            || two is 50 or 56 or 57 or 58;
    }
}
