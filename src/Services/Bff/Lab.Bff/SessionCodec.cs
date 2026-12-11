using System.Text.Json;

namespace Lab.Bff;

public sealed record StoredSession(string Open, string Sealed, DateTimeOffset LastSeenAt, long Version);

public sealed class SessionCodec(SessionCipher cipher)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record OpenPart(Guid CustomerId, string TenantId, IReadOnlyList<string> Roles, DateTimeOffset AccessExpiresAt, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

    private sealed record SecretPart(string AccessToken, string RefreshToken, string Email);

    public StoredSession Encode(SessionRecord record) => new(
        JsonSerializer.Serialize(new OpenPart(record.CustomerId, record.TenantId, record.Roles, record.AccessExpiresAt, record.CreatedAt, record.ExpiresAt), Json),
        cipher.Seal(JsonSerializer.Serialize(new SecretPart(record.AccessToken, record.RefreshToken, record.Email), Json), record.Id),
        record.LastSeenAt,
        record.Version);

    public SessionRecord? Decode(string id, StoredSession stored)
    {
        if (cipher.Open(stored.Sealed, id) is not { } secretJson)
        {
            return null;
        }

        try
        {
            var open = JsonSerializer.Deserialize<OpenPart>(stored.Open, Json);
            var secret = JsonSerializer.Deserialize<SecretPart>(secretJson, Json);
            return open is null || secret is null
                ? null
                : new SessionRecord(id, open.CustomerId, open.TenantId, secret.Email, open.Roles, secret.AccessToken, open.AccessExpiresAt, secret.RefreshToken, open.CreatedAt, open.ExpiresAt, stored.LastSeenAt, stored.Version);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
