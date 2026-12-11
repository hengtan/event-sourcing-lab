namespace Lab.Bff.Contracts;

public sealed record BffLoginRequest(string Email, string Password, string? TotpCode = null);

public sealed record BffSessionResponse(Guid CustomerId, string TenantId, string Email, IReadOnlyList<string> Roles, DateTimeOffset ExpiresAt);
