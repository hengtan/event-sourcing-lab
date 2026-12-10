using System.Security.Claims;
using Lab.SharedKernel;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;

namespace Lab.Auth;

public sealed record BearerRequired;

public static class AuthExtensions
{
    public const string Scheme = "Bearer";

    public static bool IsEnabled(this IConfiguration configuration) => !string.IsNullOrWhiteSpace(configuration["Auth:SigningKey"]);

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
        services.AddSingleton(TimeProvider.System);
        if (settings is null)
        {
            services.AddAuthorization(o => o.AddPolicy(LabPolicies.Authenticated, p => p.RequireAssertion(_ => true)));
            return services;
        }

        services.AddSingleton(settings);
        services.AddSingleton<TokenIssuer>();
        services.AddAuthentication(Scheme).AddJwtBearer(Scheme, o =>
        {
            o.MapInboundClaims = false;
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
                ClockSkew = TimeSpan.FromSeconds(30),
                NameClaimType = LabClaims.Subject,
                RoleClaimType = LabClaims.Role,
            };
        });
        services.AddAuthorization(o => o.AddPolicy(LabPolicies.Authenticated, p => p
            .AddAuthenticationSchemes(Scheme)
            .RequireAuthenticatedUser()
            .RequireClaim(LabClaims.Role, LabRoles.Customer, LabRoles.Service)));
        return services;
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

    public static string? Subject(this ClaimsPrincipal user) => user.FindFirstValue(LabClaims.Subject);

    public static bool IsService(this ClaimsPrincipal user) => user.IsInRole(LabRoles.Service);

    /// <summary>True when the caller may act for this customer: a service always, a customer only for itself, anyone when auth is off.</summary>
    public static bool MayActFor(this ClaimsPrincipal user, IConfiguration configuration, Guid customerId) =>
        !configuration.IsEnabled() || user.IsService() || string.Equals(user.Subject(), customerId.ToString(), StringComparison.OrdinalIgnoreCase);
}
