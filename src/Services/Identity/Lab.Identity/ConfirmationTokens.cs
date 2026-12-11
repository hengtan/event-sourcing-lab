using System.Collections.Concurrent;

namespace Lab.Identity;

public sealed record ConfirmationToken(string Hash, Guid CustomerId, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, DateTimeOffset? UsedAt = null);

/// <summary>Only the SHA-256 of a confirmation token is stored. Consuming one is a single atomic step, so the same token can never confirm twice.</summary>
public interface IConfirmationTokenStore
{
    Task InsertAsync(ConfirmationToken token, CancellationToken ct);

    /// <summary>Marks the token used and returns it, but only when it exists, has not expired and was not used. Anything else is null, so an unknown, expired and used token look the same.</summary>
    Task<ConfirmationToken?> ConsumeAsync(string hash, DateTimeOffset now, CancellationToken ct);

    Task RevokeForCustomerAsync(Guid customerId, CancellationToken ct);
}

public static class ConfirmationTokens
{
    public static string NewValue() => RefreshTokens.NewValue();

    public static string HashOf(string? value) => RefreshTokens.HashOf(value);
}

public sealed class InMemoryConfirmationTokenStore(TimeProvider time) : IConfirmationTokenStore
{
    private readonly ConcurrentDictionary<string, ConfirmationToken> _tokens = new(StringComparer.Ordinal);

    public int Count => _tokens.Count;

    public IReadOnlyCollection<ConfirmationToken> Snapshot() => [.. _tokens.Values];

    public Task InsertAsync(ConfirmationToken token, CancellationToken ct)
    {
        Purge();
        if (!_tokens.TryAdd(token.Hash, token))
        {
            throw new InvalidOperationException("A confirmation token with this hash already exists.");
        }

        return Task.CompletedTask;
    }

    public Task<ConfirmationToken?> ConsumeAsync(string hash, DateTimeOffset now, CancellationToken ct)
    {
        for (;;)
        {
            if (!_tokens.TryGetValue(hash, out var current) || current.ExpiresAt <= now || current.UsedAt is not null)
            {
                return Task.FromResult<ConfirmationToken?>(null);
            }

            if (_tokens.TryUpdate(hash, current with { UsedAt = now }, current))
            {
                return Task.FromResult<ConfirmationToken?>(current);
            }
        }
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

    private void Purge()
    {
        var now = time.GetUtcNow();
        foreach (var (hash, token) in _tokens)
        {
            if (token.ExpiresAt <= now)
            {
                _tokens.TryRemove(new KeyValuePair<string, ConfirmationToken>(hash, token));
            }
        }
    }
}
