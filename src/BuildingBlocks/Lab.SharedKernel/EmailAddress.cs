namespace Lab.SharedKernel;

/// <summary>The one e-mail rule every service shares. It is stricter than RFC 5322 on purpose: ASCII only, no quoted or commented forms, no punctuation that markup or a query language could use.</summary>
public static class EmailAddress
{
    public const int MaxLength = 254;
    public const int MaxLocalLength = 64;
    private const int MaxLabelLength = 63;

    public static bool TryNormalize(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (raw is null)
        {
            return false;
        }

        var candidate = raw.Trim().ToLowerInvariant();
        if (candidate.Length is 0 or > MaxLength)
        {
            return false;
        }

        var at = candidate.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0 || at != candidate.LastIndexOf('@'))
        {
            return false;
        }

        if (!ValidLocal(candidate.AsSpan(0, at)) || !ValidDomain(candidate.AsSpan(at + 1)))
        {
            return false;
        }

        normalized = candidate;
        return true;
    }

    private static bool ValidLocal(ReadOnlySpan<char> local)
    {
        if (local.Length is 0 or > MaxLocalLength || local[0] == '.' || local[^1] == '.')
        {
            return false;
        }

        for (var i = 0; i < local.Length; i++)
        {
            var c = local[i];
            if (c == '.' && local[i - 1] == '.')
            {
                return false;
            }

            if (!(IsAsciiLowerOrDigit(c) || c is '.' or '_' or '-' or '+'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ValidDomain(ReadOnlySpan<char> domain)
    {
        if (domain.Length == 0 || domain[0] == '.' || domain[^1] == '.')
        {
            return false;
        }

        var labels = 0;
        var last = default(ReadOnlySpan<char>);
        foreach (var range in domain.Split('.'))
        {
            var label = domain[range];
            if (!ValidLabel(label))
            {
                return false;
            }

            labels++;
            last = label;
        }

        return labels >= 2 && last.Length >= 2 && !AllDigits(last);
    }

    private static bool ValidLabel(ReadOnlySpan<char> label)
    {
        if (label.Length is 0 or > MaxLabelLength || label[0] == '-' || label[^1] == '-')
        {
            return false;
        }

        foreach (var c in label)
        {
            if (!(IsAsciiLowerOrDigit(c) || c == '-'))
            {
                return false;
            }
        }

        return true;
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

    private static bool IsAsciiLowerOrDigit(char c) => c is >= 'a' and <= 'z' or >= '0' and <= '9';
}
