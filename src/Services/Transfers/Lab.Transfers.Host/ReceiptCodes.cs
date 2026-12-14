using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Sqids;

namespace Lab.Transfers.Host;

/// <summary>
/// Turns the tenant's receipt sequence into a short public code such as TRF-8kQ2xzAb. The sequence first goes through a keyed Feistel
/// permutation over 40 bits, so consecutive transfers get unrelated numbers and two sequences never share one. Sqids then writes that number
/// with an alphabet shuffled by the same tenant key. Without the key a code reveals neither the sequence nor the tenant, and the code of one
/// tenant says nothing about the codes of another. The code is stored, never decoded: lookup goes by the stored value.
/// </summary>
public sealed class ReceiptCodes
{
    public const string Prefix = "TRF-";
    public const int MinimumKeyBytes = 32;
    public const int SqidLength = 8;
    public const long MaxSequence = (1L << DomainBits) - 1;

    private const int DomainBits = 40;
    private const int HalfBits = DomainBits / 2;
    private const int HalfMask = (1 << HalfBits) - 1;
    private const int Rounds = 4;
    private const string BaseAlphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    private static readonly SearchValues<char> Letters = SearchValues.Create(BaseAlphabet);
    private static readonly byte[] DerivationLabel = Encoding.UTF8.GetBytes("lab.transfers.receipt-codes.v1");

    private readonly byte[] _key;
    private readonly ConcurrentDictionary<string, (byte[] Key, SqidsEncoder<long> Encoder)> _tenants = new(StringComparer.Ordinal);

    public ReceiptCodes(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length < MinimumKeyBytes)
        {
            throw new ArgumentException($"The receipt code key needs at least {MinimumKeyBytes} bytes.", nameof(key));
        }

        _key = key;
    }

    /// <summary>
    /// Transfers:Receipts:CodeKey when set. Otherwise a key derived from Auth:SigningKey with a fixed label, so replicas agree without a new secret.
    /// Without either, a random key for the life of the process: codes already issued stay valid because they are stored, and a new code that
    /// happens to collide with an old one is caught by the unique index and replaced.
    /// </summary>
    public static byte[] KeyFrom(IConfiguration configuration)
    {
        if (configuration["Transfers:Receipts:CodeKey"] is { Length: > 0 } own)
        {
            var bytes = Encoding.UTF8.GetBytes(own);
            return bytes.Length >= MinimumKeyBytes
                ? bytes
                : throw new InvalidOperationException($"Transfers:Receipts:CodeKey must be at least {MinimumKeyBytes} bytes.");
        }

        return configuration["Auth:SigningKey"] is { Length: > 0 } auth
            ? HMACSHA256.HashData(Encoding.UTF8.GetBytes(auth), DerivationLabel)
            : RandomNumberGenerator.GetBytes(MinimumKeyBytes);
    }

    public static string NormalizeTenant(string? tenant) => (tenant ?? "default").ToLowerInvariant();

    public static bool IsWellFormed(string? code) =>
        code is { Length: > 4 } && code.StartsWith(Prefix, StringComparison.Ordinal) && code.Length - Prefix.Length is >= SqidLength and <= SqidLength + 4
        && code.AsSpan(Prefix.Length).IndexOfAnyExcept(Letters) < 0;

    public string Encode(string tenant, long sequence)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sequence, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sequence, MaxSequence);
        var (key, encoder) = _tenants.GetOrAdd(NormalizeTenant(tenant), Create);
        return Prefix + encoder.Encode(Permute(key, sequence));
    }

    private (byte[] Key, SqidsEncoder<long> Encoder) Create(string tenant)
    {
        var key = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"tenant:{tenant}"));
        return (key, new SqidsEncoder<long>(new SqidsOptions { Alphabet = Shuffle(key), MinLength = SqidLength }));
    }

    private static long Permute(byte[] key, long value)
    {
        var left = (int)(value >> HalfBits) & HalfMask;
        var right = (int)value & HalfMask;
        Span<byte> input = stackalloc byte[5];
        for (var round = 0; round < Rounds; round++)
        {
            input[0] = (byte)round;
            BinaryPrimitives.WriteInt32BigEndian(input[1..], right);
            var mixed = (BinaryPrimitives.ReadInt32BigEndian(HMACSHA256.HashData(key, input)) & HalfMask) ^ left;
            left = right;
            right = mixed;
        }

        return ((long)left << HalfBits) | (uint)right;
    }

    private static string Shuffle(byte[] key)
    {
        var letters = BaseAlphabet.ToCharArray();
        var stream = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("alphabet"));
        var block = 0;
        var offset = 0;
        for (var i = letters.Length - 1; i > 0; i--)
        {
            if (offset + 4 > stream.Length)
            {
                block++;
                stream = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"alphabet:{block}"));
                offset = 0;
            }

            var j = (int)(BinaryPrimitives.ReadUInt32BigEndian(stream.AsSpan(offset)) % (uint)(i + 1));
            offset += 4;
            (letters[i], letters[j]) = (letters[j], letters[i]);
        }

        return new string(letters);
    }
}
