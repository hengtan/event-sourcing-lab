using System.Collections.Concurrent;

namespace Lab.Identity;

/// <summary>Reset tokens follow the confirmation token rules: 256 random bits, only the SHA-256 stored, consumed in one atomic step. They live in their own store so a reset token can never confirm an e-mail and a confirmation token can never reset a password.</summary>
public interface IPasswordResetTokenStore : IConfirmationTokenStore;

public sealed class InMemoryPasswordResetTokenStore(TimeProvider time) : IPasswordResetTokenStore
{
    private readonly InMemoryConfirmationTokenStore _inner = new(time);

    public int Count => _inner.Count;

    public IReadOnlyCollection<ConfirmationToken> Snapshot() => _inner.Snapshot();

    public Task InsertAsync(ConfirmationToken token, CancellationToken ct) => _inner.InsertAsync(token, ct);

    public Task<ConfirmationToken?> ConsumeAsync(string hash, DateTimeOffset now, CancellationToken ct) => _inner.ConsumeAsync(hash, now, ct);

    public Task RevokeForCustomerAsync(Guid customerId, CancellationToken ct) => _inner.RevokeForCustomerAsync(customerId, ct);
}

public sealed record PasswordResetSettings(TimeSpan Lifetime, int MaxRequestsPerWindow, TimeSpan RequestWindow)
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(30);

    public static PasswordResetSettings Default { get; } = new(DefaultLifetime, 3, TimeSpan.FromHours(1));
}

public sealed record IssuedAccessToken(string TokenId, Guid CustomerId, DateTimeOffset ExpiresAt);

/// <summary>Remembers the id of every access token Identity hands out until it expires, so a password reset can put each live one on the shared revocation list. Services keep validating tokens offline; this store is only read by the reset.</summary>
public interface IIssuedAccessTokenStore
{
    Task RecordAsync(IssuedAccessToken token, CancellationToken ct);

    Task<IReadOnlyList<IssuedAccessToken>> LiveForAsync(Guid customerId, DateTimeOffset now, CancellationToken ct);
}

public sealed class InMemoryIssuedAccessTokenStore(TimeProvider time) : IIssuedAccessTokenStore
{
    private readonly ConcurrentDictionary<string, IssuedAccessToken> _tokens = new(StringComparer.Ordinal);

    public int Count => _tokens.Count;

    public Task RecordAsync(IssuedAccessToken token, CancellationToken ct)
    {
        Purge();
        _tokens[token.TokenId] = token;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<IssuedAccessToken>> LiveForAsync(Guid customerId, DateTimeOffset now, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<IssuedAccessToken>>([.. _tokens.Values.Where(t => t.CustomerId == customerId && t.ExpiresAt > now)]);

    private void Purge()
    {
        var now = time.GetUtcNow();
        foreach (var (id, token) in _tokens)
        {
            if (token.ExpiresAt <= now)
            {
                _tokens.TryRemove(new KeyValuePair<string, IssuedAccessToken>(id, token));
            }
        }
    }
}
