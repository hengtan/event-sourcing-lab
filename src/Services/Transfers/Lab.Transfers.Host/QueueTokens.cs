using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;

namespace Lab.Transfers.Host;

public enum TokenCheck
{
    Valid,
    Invalid,
    Expired,
}

/// <summary>
/// The queue token is the ticket id and its expiry, followed by an HMAC-SHA256 over them, the tenant and the customer. The tenant and the
/// customer are not in the token, only in the MAC, so the token reveals nothing about who holds it and fails for anyone else.
/// The format is not part of the contract: clients treat the token as an opaque string.
/// </summary>
public sealed class QueueTokens(byte[] key)
{
    public const int MaxLength = 128;
    public const int MinimumKeyBytes = 32;

    private const int PayloadBytes = 24;
    private static readonly byte[] DerivationLabel = Encoding.UTF8.GetBytes("lab.transfers.waiting-room.v1");

    /// <summary>
    /// Transfers:WaitingRoom:SigningKey when set. Otherwise a key derived from Auth:SigningKey with a fixed label, so every replica that shares
    /// the auth key agrees on the queue key without a new secret. Without either, a random key that lives as long as the process (and its queue).
    /// </summary>
    public static byte[] KeyFrom(IConfiguration configuration)
    {
        if (configuration["Transfers:WaitingRoom:SigningKey"] is { Length: > 0 } own)
        {
            var bytes = Encoding.UTF8.GetBytes(own);
            return bytes.Length >= MinimumKeyBytes
                ? bytes
                : throw new InvalidOperationException($"Transfers:WaitingRoom:SigningKey must be at least {MinimumKeyBytes} bytes.");
        }

        return configuration["Auth:SigningKey"] is { Length: > 0 } auth
            ? HMACSHA256.HashData(Encoding.UTF8.GetBytes(auth), DerivationLabel)
            : RandomNumberGenerator.GetBytes(MinimumKeyBytes);
    }

    /// <summary>True when the key comes from configuration, so every replica that reads the same settings signs and checks tokens with the same key.</summary>
    public static bool HasSharedKey(IConfiguration configuration) =>
        configuration["Transfers:WaitingRoom:SigningKey"] is { Length: > 0 } || configuration["Auth:SigningKey"] is { Length: > 0 };

    public string Issue(Guid ticketId, DateTimeOffset expiresAt, string tenant, string customer)
    {
        var payload = Payload(ticketId, expiresAt);
        return $"{WebEncoders.Base64UrlEncode(payload)}.{WebEncoders.Base64UrlEncode(Mac(payload, tenant, customer))}";
    }

    public (TokenCheck Check, Guid TicketId) Read(string? token, string tenant, string customer, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(token) || token.Length > MaxLength || token.Split('.') is not [var head, var tail])
        {
            return (TokenCheck.Invalid, Guid.Empty);
        }

        byte[] payload;
        byte[] mac;
        try
        {
            payload = WebEncoders.Base64UrlDecode(head);
            mac = WebEncoders.Base64UrlDecode(tail);
        }
        catch (FormatException)
        {
            return (TokenCheck.Invalid, Guid.Empty);
        }

        if (payload.Length != PayloadBytes || !CryptographicOperations.FixedTimeEquals(mac, Mac(payload, tenant, customer)))
        {
            return (TokenCheck.Invalid, Guid.Empty);
        }

        var ticketId = new Guid(payload.AsSpan(0, 16));
        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(16)));
        return now >= expiresAt ? (TokenCheck.Expired, ticketId) : (TokenCheck.Valid, ticketId);
    }

    private static byte[] Payload(Guid ticketId, DateTimeOffset expiresAt)
    {
        var payload = new byte[PayloadBytes];
        ticketId.TryWriteBytes(payload.AsSpan(0, 16));
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(16), expiresAt.ToUnixTimeSeconds());
        return payload;
    }

    private byte[] Mac(byte[] payload, string tenant, string customer)
    {
        var binding = Encoding.UTF8.GetBytes($"\0{tenant}\0{customer}");
        byte[] message = [.. payload, .. binding];
        return HMACSHA256.HashData(key, message);
    }
}
