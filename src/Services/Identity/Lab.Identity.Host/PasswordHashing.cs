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

    /// <summary>
    /// The hashing gate sized from the machine: slots from the core count and from PasswordHashing:Gate:MemoryBudgetMiB divided by the Argon2id memory,
    /// unless MaxConcurrent is set. MaxQueued, QueueWaitMs and RetryAfterSeconds tune how long a burst may wait before it gets a 503.
    /// </summary>
    public static HashingGateSettings GateFrom(IConfiguration configuration, Argon2Parameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var gate = configuration.GetSection(Section).GetSection("Gate");
        var budgetMiB = gate.GetValue("MemoryBudgetMiB", HashingGateSettings.DefaultMemoryBudgetBytes / (1024 * 1024));
        if (budgetMiB < 1)
        {
            throw new InvalidOperationException("PasswordHashing:Gate:MemoryBudgetMiB must be at least 1.");
        }

        var sized = HashingGateSettings.For(parameters, Environment.ProcessorCount, budgetMiB * 1024 * 1024);
        var maxConcurrent = gate.GetValue("MaxConcurrent", sized.MaxConcurrent);
        var settings = new HashingGateSettings(
            maxConcurrent,
            gate.GetValue("MaxQueued", maxConcurrent * 4),
            TimeSpan.FromMilliseconds(gate.GetValue("QueueWaitMs", (int)HashingGateSettings.DefaultQueueWait.TotalMilliseconds)),
            gate.GetValue("RetryAfterSeconds", sized.RetryAfterSeconds));
        if (!settings.IsValid)
        {
            throw new InvalidOperationException("PasswordHashing:Gate needs MaxConcurrent >= 1, MaxQueued >= 0, QueueWaitMs >= 0 and RetryAfterSeconds >= 1.");
        }

        return settings;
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
