using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;

namespace Lab.Auth;

/// <summary>Where a revoked token id lives until the token would have expired anyway. Every service reads the same store, so one write at logout is honored everywhere that shares it.</summary>
public interface ITokenRevocationStore
{
    Task RevokeAsync(string tokenId, DateTimeOffset expiresAt, CancellationToken ct);

    Task<bool> IsRevokedAsync(string tokenId, CancellationToken ct);
}

public sealed record AllowRevokedToken;

public sealed class InMemoryTokenRevocationStore(TimeProvider time) : ITokenRevocationStore
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _revoked = new(StringComparer.Ordinal);

    public int Count => _revoked.Count;

    public Task RevokeAsync(string tokenId, DateTimeOffset expiresAt, CancellationToken ct)
    {
        Purge();
        _revoked[tokenId] = expiresAt;
        return Task.CompletedTask;
    }

    public Task<bool> IsRevokedAsync(string tokenId, CancellationToken ct) =>
        Task.FromResult(_revoked.TryGetValue(tokenId, out var until) && until > time.GetUtcNow());

    public int Purge()
    {
        var now = time.GetUtcNow();
        var removed = 0;
        foreach (var (id, until) in _revoked)
        {
            if (until <= now && _revoked.TryRemove(new KeyValuePair<string, DateTimeOffset>(id, until)))
            {
                removed++;
            }
        }

        return removed;
    }
}

public static class TokenRevocationExtensions
{
    public const string TokenId = "jti";
    public const string Expiry = "exp";

    /// <summary>Revokes the token the caller authenticated with, never one named in a request. False when the token carries no id or expiry and so cannot be revoked.</summary>
    public static async Task<bool> RevokeCurrentAsync(this ITokenRevocationStore store, ClaimsPrincipal user, CancellationToken ct)
    {
        var id = user.FindFirstValue(TokenId);
        if (string.IsNullOrWhiteSpace(id) || !long.TryParse(user.FindFirstValue(Expiry), NumberStyles.None, CultureInfo.InvariantCulture, out var exp))
        {
            return false;
        }

        await store.RevokeAsync(id, DateTimeOffset.FromUnixTimeSeconds(exp) + AuthExtensions.ClockSkew, ct);
        return true;
    }

    internal static JwtBearerEvents RevocationEvents() => new() { OnTokenValidated = RejectRevokedAsync };

    private static async Task RejectRevokedAsync(TokenValidatedContext context)
    {
        if (context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<AllowRevokedToken>() is not null)
        {
            return;
        }

        var principal = context.Principal;
        if (principal is null || principal.IsInRole(LabRoles.Service) || principal.FindFirstValue(TokenId) is not { Length: > 0 } id)
        {
            return;
        }

        try
        {
            if (context.HttpContext.RequestServices.GetService(typeof(ITokenRevocationStore)) is ITokenRevocationStore store
                && await store.IsRevokedAsync(id, context.HttpContext.RequestAborted))
            {
                context.Fail("The token was revoked.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Fail("The revocation list is unavailable, so the token cannot be trusted.");
        }
    }
}
