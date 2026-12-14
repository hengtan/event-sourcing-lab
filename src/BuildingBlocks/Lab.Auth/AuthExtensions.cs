using System.Security.Claims;
using Lab.SharedKernel;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;

namespace Lab.Auth;

public sealed record BearerRequired;

public static class AuthExtensions
{
    public const string Scheme = "Bearer";

    public static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);

    public static bool IsEnabled(this IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration["Auth:SigningKey"]) || !string.IsNullOrWhiteSpace(configuration["Auth:Authority"]);

    public const string KeycloakScheme = "Keycloak";
    public const string InternalScheme = "Internal";

    public static AuthSettings? SettingsFrom(IConfiguration configuration)
    {
        var key = configuration["Auth:SigningKey"];
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        if (System.Text.Encoding.UTF8.GetByteCount(key) < AuthSettings.MinimumKeyBytes)
        {
            throw new InvalidOperationException($"Auth:SigningKey must be at least {AuthSettings.MinimumKeyBytes} bytes.");
        }

        return new AuthSettings(key, configuration["Auth:Issuer"] ?? "lab-identity", configuration["Auth:Audience"] ?? "lab");
    }

    /// <summary>With a signing key the service validates bearer tokens on the endpoints that ask for them. Without one nothing is enforced, which only suits tests and a bare dev run.</summary>
    public static IServiceCollection AddLabAuth(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<OpenApiOptions>("v1", o =>
        {
            o.AddDocumentTransformer((document, _, _) =>
            {
                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes[Scheme] = new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    BearerFormat = "JWT",
                    Description = "Access token from POST /sessions on the identity service.",
                };
                return Task.CompletedTask;
            });
            o.AddOperationTransformer((operation, context, _) =>
            {
                if (context.Description.ActionDescriptor.EndpointMetadata.OfType<BearerRequired>().Any())
                {
                    operation.Security = [new OpenApiSecurityRequirement { [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = Scheme } }] = [] }];
                    operation.Responses.TryAdd("401", new OpenApiResponse { Description = "Missing, expired or invalid access token." });
                    operation.Responses.TryAdd("403", new OpenApiResponse { Description = "The token is valid but may not act on this resource." });
                }

                return Task.CompletedTask;
            });
        });
        var settings = SettingsFrom(configuration);
        var authority = configuration["Auth:Authority"];
        var oidc = !string.IsNullOrWhiteSpace(authority);
        services.AddSingleton(TimeProvider.System);
        if (settings is null && !oidc)
        {
            services.AddAuthorization(o =>
            {
                o.AddPolicy(LabPolicies.Authenticated, p => p.RequireAssertion(_ => true));
                o.AddPolicy(LabPolicies.Staff, p => p.RequireAssertion(_ => true));
                o.AddPolicy(LabPolicies.TenantAdmin, p => p.RequireAssertion(_ => true));
            });
            return services;
        }

        services.TryAddSingleton<ITokenRevocationStore>(sp => new InMemoryTokenRevocationStore(sp.GetRequiredService<TimeProvider>()));
        if (settings is not null)
        {
            services.AddSingleton(settings);
            services.AddSingleton<TokenIssuer>();
        }

        var authentication = services.AddAuthentication(Scheme);
        if (!oidc)
        {
            authentication.AddJwtBearer(Scheme, o => ConfigureInternal(o, settings!));
        }
        else
        {
            authentication.AddPolicyScheme(Scheme, Scheme, o => o.ForwardDefaultSelector = context =>
                settings is not null && !IssuedBy(context.Request, authority!, configuration["Auth:OidcIssuer"]) ? InternalScheme : KeycloakScheme);
            if (settings is not null)
            {
                authentication.AddJwtBearer(InternalScheme, o => ConfigureInternal(o, settings));
            }

            authentication.AddJwtBearer(KeycloakScheme, o =>
            {
                o.Authority = authority;
                o.Audience = configuration["Auth:Audience"] ?? "lab";
                o.RequireHttpsMetadata = !string.Equals(configuration["Auth:RequireHttpsMetadata"], "false", StringComparison.OrdinalIgnoreCase);
                o.MapInboundClaims = false;
                o.TokenValidationParameters.ValidIssuer = configuration["Auth:OidcIssuer"] ?? authority;
                o.Events = TokenRevocationExtensions.RevocationEvents();
                o.TokenValidationParameters.ClockSkew = ClockSkew;
                o.TokenValidationParameters.NameClaimType = LabClaims.Subject;
                o.TokenValidationParameters.RoleClaimType = LabClaims.Role;
            });
        }

        services.AddAuthorization(o =>
        {
            o.AddPolicy(LabPolicies.Authenticated, p => p
                .AddAuthenticationSchemes(Scheme)
                .RequireAuthenticatedUser()
                .RequireClaim(LabClaims.Role, LabRoles.Customer, LabRoles.Service, LabRoles.Operator, LabRoles.Admin));
            o.AddPolicy(LabPolicies.Staff, p => p
                .AddAuthenticationSchemes(Scheme)
                .RequireAuthenticatedUser()
                .RequireClaim(LabClaims.Role, LabRoles.Operator, LabRoles.Admin));
            o.AddPolicy(LabPolicies.TenantAdmin, p => p
                .AddAuthenticationSchemes(Scheme)
                .RequireAuthenticatedUser()
                .RequireClaim(LabClaims.Role, LabRoles.Admin)
                .RequireClaim(LabClaims.Tenant));
        });
        return services;
    }

    private static bool IssuedBy(HttpRequest request, string authority, string? issuerOverride)
    {
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var raw = header["Bearer ".Length..].Trim();
            return string.Equals(new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(raw).Issuer, issuerOverride ?? authority, StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void ConfigureInternal(JwtBearerOptions o, AuthSettings settings)
    {
        o.MapInboundClaims = false;
        o.Events = TokenRevocationExtensions.RevocationEvents();
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = settings.Issuer,
            ValidateAudience = true,
            ValidAudience = settings.Audience,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = settings.Key,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ClockSkew = ClockSkew,
            NameClaimType = LabClaims.Subject,
            RoleClaimType = LabClaims.Role,
        };
    }

    public static WebApplication UseLabAuth(this WebApplication app)
    {
        if (app.Configuration.IsEnabled())
        {
            app.UseAuthentication();
        }

        app.UseAuthorization();
        return app;
    }

    public static TBuilder RequireCustomer<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(new BearerRequired());
        return builder.RequireAuthorization(LabPolicies.Authenticated);
    }

    public static TBuilder RequireStaff<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(new BearerRequired());
        return builder.RequireAuthorization(LabPolicies.Staff);
    }

    /// <summary>Only an admin bound to a tenant. An operator, a customer, a service and a platform admin without a tenant claim are all refused with 403.</summary>
    public static TBuilder RequireTenantAdmin<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(new BearerRequired());
        return builder.RequireAuthorization(LabPolicies.TenantAdmin);
    }

    public static string? Tenant(this ClaimsPrincipal user) => user.FindFirstValue(LabClaims.Tenant);

    /// <summary>A service token without a tenant belongs to the platform itself (tools and operations). A tenant-bound one never leaves its tenant.</summary>
    public static bool IsPlatformService(this ClaimsPrincipal user) => user.IsService() && user.Tenant() is null;

    public static bool IsStaff(this ClaimsPrincipal user) => user.IsInRole(LabRoles.Operator) || user.IsInRole(LabRoles.Admin);

    /// <summary>True when the caller may see anything of this tenant. Platform services and auth-off runs see all, everyone else only their own.</summary>
    public static bool TenantAllows(this ClaimsPrincipal user, IConfiguration configuration, string tenantId) =>
        !configuration.IsEnabled() || user.IsPlatformService() || string.Equals(user.Tenant(), tenantId, StringComparison.OrdinalIgnoreCase);

    public static string? Subject(this ClaimsPrincipal user) => user.FindFirstValue(LabClaims.Subject);

    public static bool IsService(this ClaimsPrincipal user) => user.IsInRole(LabRoles.Service);

    /// <summary>True when the caller may act for this customer: a service always, a customer only for itself, anyone when auth is off.</summary>
    public static bool MayActFor(this ClaimsPrincipal user, IConfiguration configuration, Guid customerId) =>
        !configuration.IsEnabled() || user.IsService() || string.Equals(user.Subject(), customerId.ToString(), StringComparison.OrdinalIgnoreCase);
}
