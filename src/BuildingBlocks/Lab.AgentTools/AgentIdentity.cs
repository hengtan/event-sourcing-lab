using Lab.Auth;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Lab.AgentTools;

public static class AgentScopes
{
    public const string BalanceRead = "ledger:balance:read";
    public const string StatementRead = "ledger:statement:read";
    public const string ReconciliationRead = "ledger:reconciliation:read";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { BalanceRead, StatementRead, ReconciliationRead };
}

public sealed record AgentPrincipal(string AgentId, string Tenant, IReadOnlySet<string> Scopes)
{
    public bool Has(string scope) => Scopes.Contains(scope);
}

public sealed record AgentToken(string Value, DateTimeOffset ExpiresAt);

public sealed class AgentTokenService(AuthSettings settings, TimeProvider time)
{
    public const string Audience = "lab-agent";
    public const string Role = "agent";
    public const string ScopeClaim = "scope";
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(1);

    public AgentToken Issue(string agentId, string tenant, IReadOnlyCollection<string> scopes, TimeSpan lifetime)
    {
        if (string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(tenant))
        {
            throw new ArgumentException("An agent token needs an agent id and a tenant.");
        }

        if (scopes.Count == 0 || scopes.Any(s => !AgentScopes.All.Contains(s)))
        {
            throw new ArgumentException("An agent token needs at least one known scope.");
        }

        if (lifetime <= TimeSpan.Zero || lifetime > MaxLifetime)
        {
            throw new ArgumentException($"An agent token lives at most {MaxLifetime.TotalMinutes:0} minutes.");
        }

        var now = time.GetUtcNow();
        var expires = now + lifetime;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = settings.Issuer,
            Audience = Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                [LabClaims.Subject] = agentId,
                [LabClaims.Role] = Role,
                [LabClaims.Tenant] = tenant,
                [ScopeClaim] = string.Join(' ', scopes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)),
                [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N"),
            },
            SigningCredentials = new SigningCredentials(settings.Key, SecurityAlgorithms.HmacSha256),
        };
        return new AgentToken(new JsonWebTokenHandler().CreateToken(descriptor), expires);
    }

    public async Task<AgentPrincipal?> ValidateAsync(string token)
    {
        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = settings.Issuer,
            ValidateAudience = true,
            ValidAudience = Audience,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = settings.Key,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ClockSkew = TimeSpan.FromSeconds(10),
            LifetimeValidator = (notBefore, expires, _, p) =>
            {
                var now = time.GetUtcNow().UtcDateTime;
                return expires is not null && now <= expires.Value.Add(p.ClockSkew) && (notBefore is null || now >= notBefore.Value.Subtract(p.ClockSkew));
            },
        };
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, parameters);
        if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt)
        {
            return null;
        }

        if (!jwt.TryGetClaim(LabClaims.Role, out var role) || role.Value != Role
            || !jwt.TryGetClaim(LabClaims.Tenant, out var tenant) || string.IsNullOrWhiteSpace(tenant.Value)
            || !jwt.TryGetClaim(LabClaims.Subject, out var subject) || string.IsNullOrWhiteSpace(subject.Value)
            || !jwt.TryGetClaim(ScopeClaim, out var scope))
        {
            return null;
        }

        var scopes = scope.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(AgentScopes.All.Contains).ToHashSet(StringComparer.Ordinal);
        return new AgentPrincipal(subject.Value, tenant.Value, scopes);
    }
}
