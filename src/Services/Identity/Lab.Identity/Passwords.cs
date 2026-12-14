using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Konscious.Security.Cryptography;

namespace Lab.Identity;

public static class Passwords
{
    public const int MinimumLength = 12;
}

public sealed record Argon2Parameters(int MemoryKiB, int Iterations, int Parallelism)
{
    public const int MaxMemoryKiB = 1_048_576;
    public const int MaxIterations = 10;
    public const int MaxParallelism = 16;

    public static readonly Argon2Parameters Default = new(65_536, 3, 4);

    public static readonly Argon2Parameters OwaspMinimum = new(19_456, 2, 1);

    public bool IsWithinBounds =>
        Parallelism is >= 1 and <= MaxParallelism
        && Iterations is >= 1 and <= MaxIterations
        && MemoryKiB >= 8 * Parallelism && MemoryKiB <= MaxMemoryKiB;

    public bool IsAtLeast(Argon2Parameters floor) => MemoryKiB >= floor.MemoryKiB && Iterations >= floor.Iterations;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"m={MemoryKiB},t={Iterations},p={Parallelism}");
}

/// <summary>The pepper keys by id. One key signs new hashes; every key still listed verifies the hashes made with it, which is how a rotation happens without a reset.</summary>
public sealed partial class PepperKeyRing
{
    public const int MinimumKeyBytes = 32;

    private readonly Dictionary<string, byte[]> _keys;

    public PepperKeyRing(string currentKeyId, IReadOnlyDictionary<string, byte[]> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        foreach (var (id, key) in keys)
        {
            if (!IsValidKeyId(id))
            {
                throw new ArgumentException("A pepper key id uses 1 to 32 lowercase letters, digits or hyphens.", nameof(keys));
            }

            if (key is null || key.Length < MinimumKeyBytes)
            {
                throw new ArgumentException($"The pepper key '{id}' needs at least {MinimumKeyBytes} bytes.", nameof(keys));
            }
        }

        if (!keys.ContainsKey(currentKeyId))
        {
            throw new ArgumentException($"The current pepper key '{currentKeyId}' is not among the configured keys.", nameof(currentKeyId));
        }

        CurrentKeyId = currentKeyId;
        _keys = keys.ToDictionary(k => k.Key, k => k.Value.ToArray(), StringComparer.Ordinal);
    }

    public string CurrentKeyId { get; }

    public IReadOnlyCollection<string> KeyIds => _keys.Keys;

    public static PepperKeyRing Ephemeral() =>
        new("ephemeral", new Dictionary<string, byte[]> { ["ephemeral"] = RandomNumberGenerator.GetBytes(MinimumKeyBytes) });

    public static bool IsValidKeyId(string? id) => id is not null && KeyIdPattern().IsMatch(id);

    internal bool TryApply(string keyId, string password, out byte[] peppered)
    {
        if (!_keys.TryGetValue(keyId, out var key))
        {
            peppered = [];
            return false;
        }

        peppered = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(password));
        return true;
    }

    public override string ToString() => $"PepperKeyRing(current={CurrentKeyId}, keys={_keys.Count})";

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyIdPattern();
}

public enum PasswordCheck
{
    Failed,
    Valid,
    ValidButOutdated,
}

/// <summary>
/// Hashes with Argon2id over an HMAC-SHA256 pepper and records everything needed to verify later in the string itself:
/// <c>argon2id$v=1$m=65536,t=3,p=4$k=key-id$salt$hash</c>. It still verifies the PBKDF2 hashes written before Argon2id,
/// and it reports any hash made with an older version, other parameters or another pepper key as outdated, so the caller rehashes after a good login.
/// </summary>
public sealed class PasswordHasher
{
    public const int CurrentVersion = 1;
    public const string Argon2Prefix = "argon2id";
    public const string LegacyPrefix = "pbkdf2-sha256";

    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const int LegacyMinIterations = 100_000;
    private const int LegacyMaxIterations = 5_000_000;

    private static readonly int[] SupportedVersions = [1];

    private readonly PepperKeyRing _peppers;
    private readonly Lazy<string> _dummyHash;

    public PasswordHasher(Argon2Parameters parameters, PepperKeyRing peppers)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(peppers);
        if (!parameters.IsWithinBounds)
        {
            throw new ArgumentException($"Argon2id parameters {parameters} are out of bounds.", nameof(parameters));
        }

        Parameters = parameters;
        _peppers = peppers;
        _dummyHash = new Lazy<string>(() => Hash("not-a-real-password"));
    }

    public Argon2Parameters Parameters { get; }

    public string CurrentKeyId => _peppers.CurrentKeyId;

    /// <summary>A current-format hash of a throwaway password, so a login for an unknown e-mail pays for the same Argon2id work as a real account.</summary>
    public string DummyHash => _dummyHash.Value;

    public string Hash(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        _peppers.TryApply(_peppers.CurrentKeyId, password, out var peppered);
        var hash = Argon2(peppered, salt, Parameters);
        return string.Create(CultureInfo.InvariantCulture,
            $"{Argon2Prefix}$v={CurrentVersion}${Parameters}$k={_peppers.CurrentKeyId}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");
    }

    public PasswordCheck Verify(string password, string? stored)
    {
        if (password is null || string.IsNullOrEmpty(stored))
        {
            return PasswordCheck.Failed;
        }

        if (stored.StartsWith(Argon2Prefix + "$", StringComparison.Ordinal))
        {
            return VerifyArgon2(password, stored);
        }

        if (stored.StartsWith(LegacyPrefix + "$", StringComparison.Ordinal))
        {
            return VerifyLegacy(password, stored);
        }

        return PasswordCheck.Failed;
    }

    private PasswordCheck VerifyArgon2(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 6
            || !TryReadVersion(parts[1], out var version)
            || !TryReadParameters(parts[2], out var parameters)
            || !parts[3].StartsWith("k=", StringComparison.Ordinal)
            || !TryDecode(parts[4], SaltBytes, out var salt)
            || !TryDecode(parts[5], HashBytes, out var expected))
        {
            return PasswordCheck.Failed;
        }

        var keyId = parts[3][2..];
        if (!PepperKeyRing.IsValidKeyId(keyId) || !_peppers.TryApply(keyId, password, out var peppered))
        {
            return PasswordCheck.Failed;
        }

        var actual = Argon2(peppered, salt, parameters);
        if (!CryptographicOperations.FixedTimeEquals(actual, expected))
        {
            return PasswordCheck.Failed;
        }

        return version == CurrentVersion && parameters == Parameters && keyId == _peppers.CurrentKeyId
            ? PasswordCheck.Valid
            : PasswordCheck.ValidButOutdated;
    }

    private static PasswordCheck VerifyLegacy(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var iterations)
            || iterations is < LegacyMinIterations or > LegacyMaxIterations
            || !TryDecode(parts[2], SaltBytes, out var salt)
            || !TryDecode(parts[3], HashBytes, out var expected))
        {
            return PasswordCheck.Failed;
        }

        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, HashBytes);
        return CryptographicOperations.FixedTimeEquals(actual, expected) ? PasswordCheck.ValidButOutdated : PasswordCheck.Failed;
    }

    private static byte[] Argon2(byte[] input, byte[] salt, Argon2Parameters parameters)
    {
        using var argon = new Argon2id(input)
        {
            Salt = salt,
            MemorySize = parameters.MemoryKiB,
            Iterations = parameters.Iterations,
            DegreeOfParallelism = parameters.Parallelism,
        };
        return argon.GetBytes(HashBytes);
    }

    private static bool TryReadVersion(string part, out int version)
    {
        version = 0;
        return part.StartsWith("v=", StringComparison.Ordinal)
            && int.TryParse(part.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out version)
            && SupportedVersions.Contains(version);
    }

    private static bool TryReadParameters(string part, out Argon2Parameters parameters)
    {
        parameters = Argon2Parameters.Default;
        var fields = part.Split(',');
        if (fields.Length != 3
            || !TryReadField(fields[0], "m=", out var memory)
            || !TryReadField(fields[1], "t=", out var iterations)
            || !TryReadField(fields[2], "p=", out var parallelism))
        {
            return false;
        }

        parameters = new Argon2Parameters(memory, iterations, parallelism);
        return parameters.IsWithinBounds;
    }

    private static bool TryReadField(string field, string name, out int value)
    {
        value = 0;
        return field.StartsWith(name, StringComparison.Ordinal)
            && field.Length - name.Length <= 9
            && int.TryParse(field.AsSpan(name.Length), NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryDecode(string part, int length, out byte[] bytes)
    {
        bytes = new byte[length];
        return part.Length == ((length + 2) / 3) * 4 && Convert.TryFromBase64String(part, bytes, out var written) && written == length;
    }
}
