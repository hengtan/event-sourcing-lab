using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Lab.Auth;

public sealed record AuthSettings(string SigningKey, string Issuer = "lab-identity", string Audience = "lab")
{
    public const int MinimumKeyBytes = 32;

    public SymmetricSecurityKey Key => new(Encoding.UTF8.GetBytes(SigningKey));
}

public sealed record IssuedToken(string Value, DateTimeOffset ExpiresAt);

/// <summary>Signs the short-lived access tokens every service validates. The same code mints the service-to-service token.</summary>
public sealed class TokenIssuer(AuthSettings settings, TimeProvider time)
{
    public IssuedToken Issue(string subject, string role, TimeSpan lifetime)
    {
        var now = time.GetUtcNow();
        var expires = now + lifetime;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = settings.Issuer,
            Audience = settings.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                [LabClaims.Subject] = subject,
                [LabClaims.Role] = role,
                [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N"),
            },
            SigningCredentials = new SigningCredentials(settings.Key, SecurityAlgorithms.HmacSha256),
        };
        return new IssuedToken(new JsonWebTokenHandler().CreateToken(descriptor), expires);
    }
}
