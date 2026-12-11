using System.Security.Cryptography;
using System.Text;

namespace Lab.Bff;

public sealed class SessionCipher
{
    public const int MinimumKeyBytes = 32;

    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private static readonly byte[] KeyContext = Encoding.UTF8.GetBytes("lab-bff-session-v1");

    private readonly byte[] _key;

    public SessionCipher(string configuredKey)
    {
        if (string.IsNullOrWhiteSpace(configuredKey) || Encoding.UTF8.GetByteCount(configuredKey) < MinimumKeyBytes)
        {
            throw new InvalidOperationException($"Bff:SessionKey is required and must be at least {MinimumKeyBytes} bytes: the sessions it protects hold bearer tokens.");
        }

        _key = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(configuredKey), 32, salt: [], info: KeyContext);
    }

    public string Seal(string plaintext, string sessionId)
    {
        var data = Encoding.UTF8.GetBytes(plaintext);
        var packed = new byte[NonceBytes + TagBytes + data.Length];
        var nonce = packed.AsSpan(0, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key, TagBytes);
        aes.Encrypt(nonce, data, packed.AsSpan(NonceBytes + TagBytes), packed.AsSpan(NonceBytes, TagBytes), Encoding.UTF8.GetBytes(sessionId));
        return Convert.ToBase64String(packed);
    }

    public string? Open(string sealedText, string sessionId)
    {
        try
        {
            var packed = Convert.FromBase64String(sealedText);
            if (packed.Length < NonceBytes + TagBytes)
            {
                return null;
            }

            var plain = new byte[packed.Length - NonceBytes - TagBytes];
            using var aes = new AesGcm(_key, TagBytes);
            aes.Decrypt(packed.AsSpan(0, NonceBytes), packed.AsSpan(NonceBytes + TagBytes), packed.AsSpan(NonceBytes, TagBytes), plain, Encoding.UTF8.GetBytes(sessionId));
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }
}
