using System.Security.Cryptography;
using Lab.SharedKernel;
using Microsoft.Extensions.Logging;

namespace Lab.Bff;

public sealed record LoginResult(SessionRecord? Session, IdentityRefusal? Refusal);

public sealed class SessionService(ISessionStore store, IIdentityGateway identity, BffSettings settings, TimeProvider clock, ILogger<SessionService> logger)
{
    public const string RequiredCode = "session.required";
    public const string ExpiredCode = "session.expired";
    public const string IdentityUnavailableCode = "bff.identity_unavailable";

    private static readonly TimeSpan LockLease = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LockPoll = TimeSpan.FromMilliseconds(15);

    public static readonly Error Required = Error.Unauthorized(RequiredCode, "There is no session. Sign in first.");

    public static readonly Error Expired = Error.Unauthorized(ExpiredCode, "The session ended. Sign in again.");

    public static readonly Error IdentityUnavailable = Error.Failure(IdentityUnavailableCode, "The identity service could not renew the session right now. Try again shortly.");

    public static string NewSessionId() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static bool LooksLikeSessionId(string? value) =>
        value is { Length: 43 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public async Task<LoginResult> LoginAsync(string email, string password, string? totpCode, string? clientAddress, string? replacing, CancellationToken ct)
    {
        var outcome = await identity.LoginAsync(email, password, totpCode, clientAddress, ct);
        if (outcome.Tokens is not { } tokens)
        {
            return new LoginResult(null, outcome.Refusal);
        }

        var now = clock.GetUtcNow();
        var record = new SessionRecord(
            NewSessionId(), tokens.CustomerId, tokens.TenantId, email.Trim().ToLowerInvariant(), JwtClaims.Roles(tokens.AccessToken),
            tokens.AccessToken, now.AddSeconds(tokens.ExpiresInSeconds), tokens.RefreshToken,
            now, Earliest(now + settings.AbsoluteLifetime, now.AddSeconds(tokens.RefreshExpiresInSeconds)), now, 1);
        try
        {
            await store.CreateAsync(record, TimeToLive(record, now), ct);
        }
        catch (SessionStoreUnavailableException)
        {
            await identity.RevokeAsync(tokens.AccessToken, tokens.RefreshToken, CancellationToken.None);
            throw;
        }

        LabMetrics.BffSession("created", "login");
        if (replacing is not null && LooksLikeSessionId(replacing) && replacing != record.Id)
        {
            await TryDeleteAsync(replacing, "replaced", ct);
        }

        return new LoginResult(record, null);
    }

    public async Task<Result<SessionRecord>> ResolveAsync(string? id, CancellationToken ct)
    {
        if (!LooksLikeSessionId(id))
        {
            return id is null ? Required : Expired;
        }

        var record = await store.GetAsync(id!, ct);
        if (record is null)
        {
            return Expired;
        }

        var now = clock.GetUtcNow();
        if (!record.IsAlive(settings.IdleTimeout, now))
        {
            await TryDeleteAsync(id!, now >= record.ExpiresAt ? "absolute" : "idle", ct);
            return Expired;
        }

        if (now - record.LastSeenAt >= BffSettings.TouchEvery)
        {
            if (!await store.TouchAsync(record.Id, now, TimeToLive(record, now), ct))
            {
                return Expired;
            }

            record = record with { LastSeenAt = now };
        }

        return record;
    }

    public async Task<Result<SessionRecord>> EnsureFreshAsync(SessionRecord seen, string? rejectedAccessToken, string? clientAddress, CancellationToken ct)
    {
        if (rejectedAccessToken is null && !seen.AccessExpiresWithin(settings.RefreshLead, clock.GetUtcNow()))
        {
            return seen;
        }

        var giveUp = clock.GetUtcNow() + LockWait;
        while (true)
        {
            var lease = await store.TryLockAsync(seen.Id, LockLease, ct);
            if (lease is null)
            {
                if (clock.GetUtcNow() >= giveUp)
                {
                    return IdentityUnavailable;
                }

                await Task.Delay(LockPoll, ct);
                continue;
            }

            await using (lease)
            {
                return await RefreshLockedAsync(seen.Id, rejectedAccessToken, clientAddress, ct);
            }
        }
    }

    public async Task LogoutAsync(SessionRecord session, string? clientAddress, CancellationToken ct)
    {
        var fresh = await EnsureFreshAsync(session, null, clientAddress, ct);
        if (fresh.IsSuccess)
        {
            session = fresh.Value;
            await identity.RevokeAsync(session.AccessToken, session.RefreshToken, ct);
        }

        await store.DeleteAsync(session.Id, ct);
        LabMetrics.BffSession("ended", "logout");
    }

    public async Task<SessionRecord> RotateIdAsync(SessionRecord session, CancellationToken ct)
    {
        var rotated = session with { Id = NewSessionId(), Version = 1 };
        await store.CreateAsync(rotated, TimeToLive(rotated, clock.GetUtcNow()), ct);
        await store.DeleteAsync(session.Id, ct);
        LabMetrics.BffSession("created", "rotated");
        LabMetrics.BffSession("ended", "rotated");
        return rotated;
    }

    private async Task<Result<SessionRecord>> RefreshLockedAsync(string id, string? rejected, string? clientAddress, CancellationToken ct)
    {
        var current = await store.GetAsync(id, ct);
        if (current is null)
        {
            return Expired;
        }

        var now = clock.GetUtcNow();
        if (rejected is null ? !current.AccessExpiresWithin(settings.RefreshLead, now) : current.AccessToken != rejected)
        {
            LabMetrics.BffRefresh("joined");
            return current;
        }

        var outcome = await identity.RefreshAsync(current.RefreshToken, clientAddress, ct);
        switch (outcome.Verdict)
        {
            case RefreshVerdict.Renewed:
                var tokens = outcome.Tokens!;
                var renewedAt = clock.GetUtcNow();
                var next = current with
                {
                    AccessToken = tokens.AccessToken,
                    AccessExpiresAt = renewedAt.AddSeconds(tokens.ExpiresInSeconds),
                    RefreshToken = tokens.RefreshToken,
                    ExpiresAt = Earliest(current.ExpiresAt, renewedAt.AddSeconds(tokens.RefreshExpiresInSeconds)),
                    Roles = JwtClaims.Roles(tokens.AccessToken),
                    LastSeenAt = renewedAt,
                    Version = current.Version + 1,
                };
                if (!await store.ReplaceAsync(next, current.Version, TimeToLive(next, renewedAt), ct))
                {
                    LabMetrics.BffRefresh("lost");
                    return Expired;
                }

                LabMetrics.BffRefresh("renewed");
                return next;
            case RefreshVerdict.Rejected:
                LabMetrics.BffRefresh("rejected");
                logger.LogWarning("The identity service rejected a refresh token (reuse or revocation); the session was ended.");
                await TryDeleteAsync(id, "refresh_rejected", ct);
                return Expired;
            default:
                LabMetrics.BffRefresh("unavailable");
                return rejected is null && current.AccessExpiresAt > now ? current : IdentityUnavailable;
        }
    }

    private async Task TryDeleteAsync(string id, string reason, CancellationToken ct)
    {
        try
        {
            await store.DeleteAsync(id, ct);
            LabMetrics.BffSession("ended", reason);
        }
        catch (SessionStoreUnavailableException)
        {
            logger.LogWarning("The session store was unreachable while ending a session ({Reason}).", reason);
        }
    }

    private TimeSpan TimeToLive(SessionRecord record, DateTimeOffset now)
    {
        var left = record.ExpiresAt - now;
        return left < settings.IdleTimeout ? left : settings.IdleTimeout;
    }

    private static DateTimeOffset Earliest(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
