using System.Security.Cryptography;
using System.Text;

namespace Lab.EventSourcing;

/// <summary>
/// An id computed from what a keyed write is (<paramref name="kind"/>), whom it belongs to (<paramref name="owner"/>: a tenant or a stream)
/// and its Idempotency-Key, so every attempt of the same write gets the same id, even in another process after the key cache was lost or the
/// key reservation expired. It is a version 8 UUID, which nothing else in the lab generates (random ids are version 4, generated ones
/// version 7), so an aggregate can tell a derived event id from the id alone. See docs/GATEWAY.md.
/// </summary>
public static class DerivedId
{
    public const int Version = 8;

    public static Guid For(string kind, string owner, string idempotencyKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{kind}\n{owner}\n{idempotencyKey}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[6] = (byte)((bytes[6] & 0x0F) | (Version << 4));
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    public static bool IsDerived(Guid id) => id.Version == Version;
}
