namespace Lab.Bff;

public sealed record IdentityTokens(string AccessToken, int ExpiresInSeconds, Guid CustomerId, string TenantId, string RefreshToken, int RefreshExpiresInSeconds);

public sealed record IdentityRefusal(int Status, string? Body, int? RetryAfterSeconds);

public sealed record LoginOutcome(IdentityTokens? Tokens, IdentityRefusal? Refusal)
{
    public static LoginOutcome Granted(IdentityTokens tokens) => new(tokens, null);

    public static LoginOutcome Refused(IdentityRefusal refusal) => new(null, refusal);
}

public enum RefreshVerdict { Renewed, Rejected, Unavailable }

public sealed record RefreshOutcome(RefreshVerdict Verdict, IdentityTokens? Tokens)
{
    public static RefreshOutcome Renewed(IdentityTokens tokens) => new(RefreshVerdict.Renewed, tokens);

    public static readonly RefreshOutcome Rejected = new(RefreshVerdict.Rejected, null);

    public static readonly RefreshOutcome Unavailable = new(RefreshVerdict.Unavailable, null);
}

public interface IIdentityGateway
{
    Task<LoginOutcome> LoginAsync(string email, string password, string? totpCode, string? clientAddress, CancellationToken ct);

    Task<RefreshOutcome> RefreshAsync(string refreshToken, string? clientAddress, CancellationToken ct);

    Task<bool> RevokeAsync(string accessToken, string refreshToken, CancellationToken ct);
}
