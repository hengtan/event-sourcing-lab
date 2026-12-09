using System.Security.Cryptography;
using System.Text;

namespace Lab.Privacy;

/// <summary>One data-encryption key per data subject. Deleting that key is how a subject is erased everywhere at once.</summary>
public interface IKeyStore
{
    /// <summary>Returns the subject's key, creating it atomically when the subject has none yet.</summary>
    Task<byte[]> GetOrCreateAsync(Guid subject, CancellationToken ct);

    Task<byte[]?> FindAsync(Guid subject, CancellationToken ct);

    /// <summary>True when a key existed. Calling it again is harmless, so a retried erase request stays idempotent.</summary>
    Task<bool> DeleteAsync(Guid subject, CancellationToken ct);
}

public interface IPersonalDataProtector
{
    Task<string> ProtectAsync(Guid subject, string plain, CancellationToken ct);

    /// <summary>Null means the subject was erased: the ciphertext is still there but nobody can read it anymore.</summary>
    Task<string?> RevealAsync(Guid subject, string protectedValue, CancellationToken ct);

    Task<bool> EraseAsync(Guid subject, CancellationToken ct);
}

/// <summary>AES-256-GCM with a random nonce. The layout is nonce (12) + tag (16) + ciphertext.</summary>
public static class AesGcmBox
{
    public const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(KeySize);

    public static byte[] Seal(byte[] key, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> context)
    {
        var box = new byte[NonceSize + TagSize + plain.Length];
        var nonce = box.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, box.AsSpan(NonceSize + TagSize), box.AsSpan(NonceSize, TagSize), context);
        return box;
    }

    /// <summary>The context is authenticated, so a box sealed for one subject fails to open for another.</summary>
    public static byte[] Open(byte[] key, ReadOnlySpan<byte> box, ReadOnlySpan<byte> context)
    {
        if (box.Length < NonceSize + TagSize)
        {
            throw new CryptographicException("The protected value is too short.");
        }

        var plain = new byte[box.Length - NonceSize - TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(box[..NonceSize], box[(NonceSize + TagSize)..], box.Slice(NonceSize, TagSize), plain, context);
        return plain;
    }
}

public sealed class PersonalDataProtector(IKeyStore keys) : IPersonalDataProtector
{
    public const string Prefix = "pii:v1:";

    public static bool IsProtected(string value) => value.StartsWith(Prefix, StringComparison.Ordinal);

    public async Task<string> ProtectAsync(Guid subject, string plain, CancellationToken ct)
    {
        var key = await keys.GetOrCreateAsync(subject, ct);
        return Prefix + Convert.ToBase64String(AesGcmBox.Seal(key, Encoding.UTF8.GetBytes(plain), subject.ToByteArray()));
    }

    public async Task<string?> RevealAsync(Guid subject, string protectedValue, CancellationToken ct)
    {
        if (!IsProtected(protectedValue))
        {
            throw new FormatException("The value was not produced by the personal data protector.");
        }

        var key = await keys.FindAsync(subject, ct);
        if (key is null)
        {
            return null;
        }

        var box = Convert.FromBase64String(protectedValue[Prefix.Length..]);
        return Encoding.UTF8.GetString(AesGcmBox.Open(key, box, subject.ToByteArray()));
    }

    public Task<bool> EraseAsync(Guid subject, CancellationToken ct) => keys.DeleteAsync(subject, ct);
}
