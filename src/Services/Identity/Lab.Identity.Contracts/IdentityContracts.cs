namespace Lab.Identity.Contracts;

public sealed record RegisterRequest(string Email, string Password);

public sealed record RegisteredResponse(Guid CustomerId);

public sealed record LoginRequest(string Email, string Password, string? TotpCode = null);

public sealed record SessionResponse(string AccessToken, string TokenType, int ExpiresInSeconds, Guid CustomerId);

public sealed record ProfileResponse(Guid CustomerId, string Email, bool TotpEnabled);

public sealed record TotpEnrollmentResponse(string Secret, string OtpauthUri);

public sealed record TotpConfirmRequest(string Code);
