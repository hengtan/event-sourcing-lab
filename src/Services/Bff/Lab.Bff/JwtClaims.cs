using System.Text.Json;

namespace Lab.Bff;

public static class JwtClaims
{
    public static IReadOnlyList<string> Roles(string jwt)
    {
        var payload = jwt.Split('.') is { Length: 3 } parts ? parts[1] : null;
        if (payload is null)
        {
            return [];
        }

        try
        {
            var padded = payload.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
            using var json = JsonDocument.Parse(Convert.FromBase64String(padded));
            if (!json.RootElement.TryGetProperty("role", out var role))
            {
                return [];
            }

            return role.ValueKind switch
            {
                JsonValueKind.String => [role.GetString()!],
                JsonValueKind.Array => [.. role.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!)],
                _ => [],
            };
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return [];
        }
    }
}
