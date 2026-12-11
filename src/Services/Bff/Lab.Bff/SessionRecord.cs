namespace Lab.Bff;

public sealed record SessionRecord(
    string Id,
    Guid CustomerId,
    string TenantId,
    string Email,
    IReadOnlyList<string> Roles,
    string AccessToken,
    DateTimeOffset AccessExpiresAt,
    string RefreshToken,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset LastSeenAt,
    long Version)
{
    public bool AccessExpiresWithin(TimeSpan lead, DateTimeOffset now) => AccessExpiresAt - now <= lead;

    public bool IsAlive(TimeSpan idle, DateTimeOffset now) => now < ExpiresAt && now - LastSeenAt < idle;
}
