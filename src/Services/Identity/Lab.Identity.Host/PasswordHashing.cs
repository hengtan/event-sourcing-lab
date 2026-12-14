using Microsoft.Extensions.Configuration;

namespace Lab.Identity.Host;

public static class PasswordHashing
{
    public const string Section = "PasswordHashing";

    public static PasswordHasher From(IConfiguration configuration)
    {
        var section = configuration.GetSection(Section);
        var development = EmailRegistration.IsDevelopment(configuration);

        var argon = section.GetSection("Argon2");
        var parameters = new Argon2Parameters(
            argon.GetValue("MemoryKiB", Argon2Parameters.Default.MemoryKiB),
            argon.GetValue("Iterations", Argon2Parameters.Default.Iterations),
            argon.GetValue("Parallelism", Argon2Parameters.Default.Parallelism));
        if (!parameters.IsWithinBounds)
        {
            throw new InvalidOperationException(
                $"PasswordHashing:Argon2 is out of bounds: Parallelism 1 to {Argon2Parameters.MaxParallelism}, Iterations 1 to {Argon2Parameters.MaxIterations}, MemoryKiB from 8 x Parallelism to {Argon2Parameters.MaxMemoryKiB}.");
        }

        if (!development && !parameters.IsAtLeast(Argon2Parameters.OwaspMinimum))
        {
            throw new InvalidOperationException(
                $"PasswordHashing:Argon2 below {Argon2Parameters.OwaspMinimum} only runs in Development: raise MemoryKiB and Iterations.");
        }

        return new PasswordHasher(parameters, Peppers(section.GetSection("Pepper"), development));
    }

    private static PepperKeyRing Peppers(IConfigurationSection pepper, bool development)
    {
        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? firstId = null;
        foreach (var entry in pepper.GetSection("Keys").GetChildren())
        {
            var id = entry["Id"]?.Trim();
            var secret = entry["Secret"]?.Trim();
            if (string.IsNullOrEmpty(id) && string.IsNullOrEmpty(secret))
            {
                continue;
            }

            if (!PepperKeyRing.IsValidKeyId(id))
            {
                throw new InvalidOperationException($"PasswordHashing:Pepper:Keys:{entry.Key}:Id needs 1 to 32 lowercase letters, digits or hyphens.");
            }

            if (string.IsNullOrEmpty(secret) || !TryDecode(secret, out var key) || key.Length < PepperKeyRing.MinimumKeyBytes)
            {
                throw new InvalidOperationException(
                    $"PasswordHashing:Pepper:Keys:{entry.Key}:Secret must be base64 of at least {PepperKeyRing.MinimumKeyBytes} bytes (openssl rand -base64 32).");
            }

            if (!keys.TryAdd(id!, key))
            {
                throw new InvalidOperationException($"PasswordHashing:Pepper:Keys lists the key id '{id}' twice.");
            }

            firstId ??= id;
        }

        var current = pepper["CurrentKeyId"]?.Trim();
        if (string.IsNullOrEmpty(current))
        {
            current = firstId;
        }

        if (current is null || !keys.ContainsKey(current))
        {
            if (development && keys.Count == 0)
            {
                return PepperKeyRing.Ephemeral();
            }

            throw new InvalidOperationException(
                "PasswordHashing:Pepper needs the current key: set PasswordHashing:Pepper:Keys:0:Id and :Secret (and CurrentKeyId when it is not the first). Identity never hashes passwords without a pepper outside Development.");
        }

        return new PepperKeyRing(current, keys);
    }

    private static bool TryDecode(string value, out byte[] bytes)
    {
        var buffer = new byte[value.Length];
        if (Convert.TryFromBase64String(value, buffer, out var written))
        {
            bytes = buffer[..written];
            return true;
        }

        bytes = [];
        return false;
    }
}
