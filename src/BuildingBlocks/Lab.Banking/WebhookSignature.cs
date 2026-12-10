using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Lab.Banking;

/// <summary>
/// The header looks like <c>t=1767600000,v1=ab12...</c>, and the signature covers <c>{t}.{body}</c> with HMAC-SHA256.
/// The timestamp is signed too, so a captured webhook cannot be replayed later. During a secret rotation the header can carry several v1 values.
/// </summary>
public static class WebhookSignature
{
    public const string Header = "Bank-Signature";

    public static readonly TimeSpan DefaultTolerance = TimeSpan.FromMinutes(5);

    public static string Sign(string secret, DateTimeOffset at, string body) =>
        $"t={at.ToUnixTimeSeconds()},v1={Mac(secret, at.ToUnixTimeSeconds(), body)}";

    public static bool Verify(string secret, string? header, string body, DateTimeOffset now, TimeSpan? tolerance = null)
    {
        if (string.IsNullOrWhiteSpace(header) || string.IsNullOrEmpty(secret))
        {
            return false;
        }

        long? timestamp = null;
        var candidates = new List<string>();
        foreach (var part in header.Split(','))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2)
            {
                continue;
            }

            if (pair[0].Trim() == "t" && long.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var t))
            {
                timestamp = t;
            }
            else if (pair[0].Trim() == "v1")
            {
                candidates.Add(pair[1].Trim());
            }
        }

        if (timestamp is null || candidates.Count == 0)
        {
            return false;
        }

        if ((now - DateTimeOffset.FromUnixTimeSeconds(timestamp.Value)).Duration() > (tolerance ?? DefaultTolerance))
        {
            return false;
        }

        var expected = Encoding.ASCII.GetBytes(Mac(secret, timestamp.Value, body));
        return candidates.Any(c => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(c), expected));
    }

    private static string Mac(string secret, long timestamp, string body)
    {
        var key = Encoding.UTF8.GetBytes(secret);
        var payload = Encoding.UTF8.GetBytes($"{timestamp.ToString(CultureInfo.InvariantCulture)}.{body}");
        return Convert.ToHexString(HMACSHA256.HashData(key, payload)).ToLowerInvariant();
    }
}
