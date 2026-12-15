using System.Globalization;
using System.Text.Json;

namespace Lab.Gateway.Strangler;

public sealed record ParityReport(IReadOnlyList<string> Differences)
{
    public bool Match => Differences.Count == 0;
}

/// <summary>
/// Compares the answer the client got with the shadow answer. JSON bodies are compared by meaning: property order does not matter,
/// array order does, and numbers compare by value. The report names the paths that differ and never the values, so a mismatch can
/// be logged without leaking a balance.
/// </summary>
public static class ParityComparer
{
    public const int MaxDifferences = 10;

    public static ParityReport Compare(int primaryStatus, ReadOnlyMemory<byte> primaryBody, int shadowStatus, ReadOnlyMemory<byte> shadowBody, IReadOnlySet<string> ignoreFields)
    {
        var differences = new List<string>();
        if (primaryStatus != shadowStatus)
        {
            differences.Add("status");
        }

        if (TryParse(primaryBody) is { } primary && TryParse(shadowBody) is { } shadow)
        {
            using (primary)
            using (shadow)
            {
                Walk(primary.RootElement, shadow.RootElement, "$", ignoreFields, differences);
            }
        }
        else if (!primaryBody.Span.SequenceEqual(shadowBody.Span))
        {
            differences.Add("body");
        }

        return new ParityReport(differences);
    }

    private static JsonDocument? TryParse(ReadOnlyMemory<byte> body)
    {
        if (body.IsEmpty)
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Walk(JsonElement a, JsonElement b, string path, IReadOnlySet<string> ignore, List<string> differences)
    {
        if (differences.Count >= MaxDifferences)
        {
            return;
        }

        if (a.ValueKind != b.ValueKind)
        {
            differences.Add(path);
            return;
        }

        switch (a.ValueKind)
        {
            case JsonValueKind.Object:
                var names = a.EnumerateObject().Select(p => p.Name).Union(b.EnumerateObject().Select(p => p.Name), StringComparer.Ordinal)
                    .Where(n => !ignore.Contains(n)).Order(StringComparer.Ordinal);
                foreach (var name in names)
                {
                    var child = $"{path}.{name}";
                    if (a.TryGetProperty(name, out var left) && b.TryGetProperty(name, out var right))
                    {
                        Walk(left, right, child, ignore, differences);
                    }
                    else if (differences.Count < MaxDifferences)
                    {
                        differences.Add(child);
                    }
                }

                break;
            case JsonValueKind.Array:
                var la = a.GetArrayLength();
                var lb = b.GetArrayLength();
                if (la != lb)
                {
                    differences.Add($"{path}.length");
                }

                for (var i = 0; i < Math.Min(la, lb); i++)
                {
                    Walk(a[i], b[i], string.Create(CultureInfo.InvariantCulture, $"{path}[{i}]"), ignore, differences);
                }

                break;
            case JsonValueKind.Number:
                var same = a.TryGetDecimal(out var da) && b.TryGetDecimal(out var db) ? da == db : a.GetRawText() == b.GetRawText();
                if (!same)
                {
                    differences.Add(path);
                }

                break;
            case JsonValueKind.String:
                if (!string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal))
                {
                    differences.Add(path);
                }

                break;
        }
    }
}
