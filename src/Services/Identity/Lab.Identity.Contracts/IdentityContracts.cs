namespace Lab.Identity.Contracts;

public sealed record RegisterRequest(string Email, string Password, string? Tenant = null);

public sealed record RegistrationAcceptedResponse(string Status = "accepted");

public sealed record ConfirmEmailRequest(string Token);

public sealed record ResendConfirmationRequest(string Email);

public sealed record PasswordResetRequest(string Email);

public sealed record ResetPasswordRequest(string Token, string NewPassword);

public sealed record LoginRequest(string Email, string Password, string? TotpCode = null);

public sealed record SessionResponse(string AccessToken, string TokenType, int ExpiresInSeconds, Guid CustomerId, string TenantId, string RefreshToken, int RefreshExpiresInSeconds);

public sealed record RefreshRequest(string RefreshToken);

public sealed record LogoutRequest(string? RefreshToken = null);

public sealed record ProfileResponse(Guid CustomerId, string Email, bool TotpEnabled, string TenantId);

public sealed record BankResponse(string Id, string Name, string Currency, string TimeZone, string Locale);

public sealed record TenantSettingsResponse(string Id, string Name, string Currency, string TimeZone, string Locale, decimal MaxOperation, bool KycRequired);

public sealed record TotpEnrollmentResponse(string Secret, string OtpauthUri);

public sealed record TotpConfirmRequest(string Code);
