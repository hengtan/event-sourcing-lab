using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Lab.Identity;

public sealed record RefreshToken(
    string Hash, Guid FamilyId, Guid CustomerId, string TenantId, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, DateTimeOffset? UsedAt = null, string? ReplacedBy = null);

public enum RefreshOutcome
{
    Rotated,
    Reused,
    Rejected,
}

public sealed record RefreshConsumption(RefreshOutcome Outcome, RefreshToken? Token);

/// <summary>Only the SHA-256 of a refresh token is ever stored. Consuming one is a single atomic step, so two requests that present the same token can never both win.</summary>
public interface IRefreshTokenStore
{
    Task InsertAsync(RefreshToken token, CancellationToken ct);

    /// <summary>Marks the token used and points it at its replacement, but only when it exists, has not expired and was not used. Rotated carries the token as it was; Reused means it existed and had been used already; Rejected is unknown or expired.</summary>
    Task<RefreshConsumption> ConsumeAsync(string hash, string replacedBy, DateTimeOffset now, CancellationToken ct);

    Task<RefreshToken?> FindAsync(string hash, CancellationToken ct);

    Task RevokeFamilyAsync(Guid familyId, CancellationToken ct);

    /// <summary>Deletes every refresh token of the customer, in every family, used or not.</summary>
    Task RevokeForCustomerAsync(Guid customerId, CancellationToken ct);
}

public static class RefreshTokens
{
    public const int Bytes = 32;
    public const int MaxLength = 256;

    public static string NewValue() => Base64Url(RandomNumberGenerator.GetBytes(Bytes));

    public static string HashOf(string? value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value is { Length: <= MaxLength } ? value : string.Empty))).ToLowerInvariant();

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed class InMemoryRefreshTokenStore(TimeProvider time) : IRefreshTokenStore
{
    private readonly ConcurrentDictionary<string, RefreshToken> _tokens = new(StringComparer.Ordinal);

    public int Count => _tokens.Count;

    public IReadOnlyCollection<RefreshToken> Snapshot() => [.. _tokens.Values];

    public Task InsertAsync(RefreshToken token, CancellationToken ct)
    {
        Purge();
        if (!_tokens.TryAdd(token.Hash, token))
        {
            throw new InvalidOperationException("A refresh token with this hash already exists.");
        }

        return Task.CompletedTask;
    }

    public Task<RefreshConsumption> ConsumeAsync(string hash, string replacedBy, DateTimeOffset now, CancellationToken ct)
    {
        for (;;)
        {
            if (!_tokens.TryGetValue(hash, out var current) || current.ExpiresAt <= now)
            {
                return Task.FromResult(new RefreshConsumption(RefreshOutcome.Rejected, null));
            }

            if (current.UsedAt is not null)
            {
                return Task.FromResult(new RefreshConsumption(RefreshOutcome.Reused, current));
            }

            if (_tokens.TryUpdate(hash, current with { UsedAt = now, ReplacedBy = replacedBy }, current))
            {
                return Task.FromResult(new RefreshConsumption(RefreshOutcome.Rotated, current));
            }
        }
    }

    public Task<RefreshToken?> FindAsync(string hash, CancellationToken ct) => Task.FromResult(_tokens.GetValueOrDefault(hash));

    public Task RevokeFamilyAsync(Guid familyId, CancellationToken ct)
    {
        foreach (var (hash, token) in _tokens)
        {
            if (token.FamilyId == familyId)
            {
                _tokens.TryRemove(hash, out _);
            }
        }

        return Task.CompletedTask;
    }

    public Task RevokeForCustomerAsync(Guid customerId, CancellationToken ct)
    {
        foreach (var (hash, token) in _tokens)
        {
            if (token.CustomerId == customerId)
            {
                _tokens.TryRemove(hash, out _);
            }
        }

        return Task.CompletedTask;
    }

    public int Purge()
    {
        var now = time.GetUtcNow();
        var removed = 0;
        foreach (var (hash, token) in _tokens)
        {
            if (token.ExpiresAt <= now && _tokens.TryRemove(new KeyValuePair<string, RefreshToken>(hash, token)))
            {
                removed++;
            }
        }

        return removed;
    }
}
