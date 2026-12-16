using System.Security.Claims;
using System.Text.Encodings.Web;
using Lab.SharedKernel;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Routing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;

namespace Lab.Auth;

public sealed record BearerRequired;

public static class AuthExtensions
{
    public const string Scheme = "Bearer";

    public static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);

    public const string JwksUrlSetting = "Auth:JwksUrl";
    public const string JwksPath = "/.well-known/jwks.json";
    public const string SharedKeyRolesSetting = "Auth:Es256:SharedKeyRoles";
    public const string OpenWhenUnconfiguredSetting = "Auth:OpenWhenUnconfigured";

    public static bool IsEnabled(this IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration["Auth:SigningKey"]) || !string.IsNullOrWhiteSpace(configuration["Auth:Authority"])
        || !string.IsNullOrWhiteSpace(configuration[JwksUrlSetting]) || !string.IsNullOrWhiteSpace(configuration[Es256KeyRing.KeysSetting]);

    /// <summary>
    /// True when the host has no authentication configured and may run with every policy admitting any caller: only when the host itself is
    /// in Development, or when a test host says so with <c>Auth:OpenWhenUnconfigured=true</c>. Missing configuration alone never opens a
    /// host, and a host that has authentication configured never runs open, whatever the environment or that setting say.
    /// </summary>
    public static bool RunsOpen(this IConfiguration configuration, IHostEnvironment environment) =>
        !configuration.IsEnabled() && (IsDevelopment(configuration, environment) || configuration.GetValue(OpenWhenUnconfiguredSetting, false));

    private static readonly string[] EnvironmentKeys = ["ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT", "environment"];

    /// <summary>
    /// The host's own <see cref="IHostEnvironment"/> decides, because it is what the host resolved from its two variables and from
    /// <c>--environment</c>. A configuration key cannot stand in for it: an unprefixed <c>ENVIRONMENT</c> variable, a settings file or any
    /// other source can put Development under one of these keys while the host is in Production. The keys only take the answer away: when
    /// the host says Development and one of them names anything else, as when a variable says Production and the command line says
    /// Development, the host does not count as Development.
    /// </summary>
    private static bool IsDevelopment(IConfiguration configuration, IHostEnvironment environment) =>
        environment.IsDevelopment()
        && EnvironmentKeys.Select(key => configuration[key]).Where(value => !string.IsNullOrWhiteSpace(value))
            .All(value => string.Equals(value, "Development", StringComparison.OrdinalIgnoreCase));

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

    /// <summary>
    /// With a signing key the service validates bearer tokens and denies by default: an endpoint without a policy of its own falls back to
    /// requiring an authenticated caller, so only a route marked <c>AllowAnonymous</c> is open. Without any authentication configured the
    /// host fails closed: the same policies stay in place over a scheme that authenticates nobody, so every route that is not anonymous
    /// answers 401. Nothing is enforced only where <see cref="RunsOpen"/> says so, in a host that is itself in Development or in a test host
    /// that asked for it.
    /// </summary>
    public static IServiceCollection AddLabAuth(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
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
        var ring = Es256KeyRing.From(configuration);
        var jwksUrl = configuration[JwksUrlSetting];
        var es256 = ring is not null || !string.IsNullOrWhiteSpace(jwksUrl);
        var internalTokens = settings is not null || es256;
        var authority = configuration["Auth:Authority"];
        var oidc = !string.IsNullOrWhiteSpace(authority);
        services.AddSingleton(TimeProvider.System);
        if (!internalTokens && !oidc)
        {
            if (!configuration.RunsOpen(environment))
            {
                services.AddAuthentication(Scheme).AddScheme<AuthenticationSchemeOptions, AuthenticatesNobody>(Scheme, _ => { });
                return services.AddDenyByDefault();
            }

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
            services.AddSingleton(sp => new TokenIssuer(settings, sp.GetRequiredService<TimeProvider>(), sp.GetService<Es256KeyRing>()));
        }

        var validation = new InternalValidation(
            settings,
            configuration["Auth:Issuer"] ?? settings?.Issuer ?? "lab-identity",
            configuration["Auth:Audience"] ?? settings?.Audience ?? "lab",
            es256,
            SharedKeyRolesFrom(configuration));
        if (es256)
        {
            AddJwks(services, configuration, ring, jwksUrl);
        }

        var authentication = services.AddAuthentication(Scheme);
        if (!oidc)
        {
            authentication.AddJwtBearer(Scheme, o => ConfigureInternal(o, validation));
            ResolveFromJwks(services, Scheme, validation);
        }
        else
        {
            authentication.AddPolicyScheme(Scheme, Scheme, o => o.ForwardDefaultSelector = context =>
                internalTokens && !IssuedBy(context.Request, authority!, configuration["Auth:OidcIssuer"]) ? InternalScheme : KeycloakScheme);
            if (internalTokens)
            {
                authentication.AddJwtBearer(InternalScheme, o => ConfigureInternal(o, validation));
                ResolveFromJwks(services, InternalScheme, validation);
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

        return services.AddDenyByDefault();
    }

    private static IServiceCollection AddDenyByDefault(this IServiceCollection services)
    {
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, UnmatchedPathPassesThrough>();
        services.AddAuthorization(o =>
        {
            o.FallbackPolicy = new AuthorizationPolicyBuilder(Scheme).RequireAuthenticatedUser().Build();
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

    private sealed record InternalValidation(AuthSettings? Settings, string Issuer, string Audience, bool Es256, IReadOnlySet<string> SharedKeyRoles);

    /// <summary>
    /// The roles an HS256 token may carry once ES256 is on: <c>service</c> by default. A host may also admit <c>operator</c> for a peer that mints
    /// operator tokens with the shared key (the ledger for the agent tools); customer and admin are never accepted from the shared key.
    /// </summary>
    private static HashSet<string> SharedKeyRolesFrom(IConfiguration configuration)
    {
        var raw = configuration[SharedKeyRolesSetting];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new HashSet<string>(StringComparer.Ordinal) { LabRoles.Service };
        }

        var roles = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        if (roles.Count == 0 || roles.Any(r => r is not (LabRoles.Service or LabRoles.Operator)))
        {
            throw new InvalidOperationException($"{SharedKeyRolesSetting} may only list {LabRoles.Service} and {LabRoles.Operator}.");
        }

        return roles;
    }

    private static bool OnlySharedKeyRoles(ClaimsPrincipal? principal, IReadOnlySet<string> allowed)
    {
        var roles = principal?.FindAll(LabClaims.Role).Select(c => c.Value).ToList() ?? [];
        return roles.Count > 0 && roles.TrueForAll(allowed.Contains);
    }

    private static void AddJwks(IServiceCollection services, IConfiguration configuration, Es256KeyRing? ring, string? jwksUrl)
    {
        var options = new JwksCacheOptions(
            TimeSpan.FromSeconds(configuration.GetValue("Auth:Jwks:CacheSeconds", (int)JwksCacheOptions.Default.Lifetime.TotalSeconds)),
            TimeSpan.FromSeconds(configuration.GetValue("Auth:Jwks:MinRefreshSeconds", (int)JwksCacheOptions.Default.MinimumRefreshInterval.TotalSeconds)));
        if (options.Lifetime <= TimeSpan.Zero || options.MinimumRefreshInterval < TimeSpan.Zero || options.MinimumRefreshInterval > options.Lifetime)
        {
            throw new InvalidOperationException("Auth:Jwks:CacheSeconds must be positive and Auth:Jwks:MinRefreshSeconds between 0 and it.");
        }

        if (ring is not null)
        {
            services.AddSingleton(ring);
            services.AddSingleton<IJwksSource>(new LocalJwksSource(ring));
        }
        else
        {
            if (!Uri.TryCreate(jwksUrl, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException($"{JwksUrlSetting} must be an absolute http or https URL.");
            }

            services.AddHttpClient(HttpJwksSource.ClientName, c => c.Timeout = TimeSpan.FromSeconds(5));
            services.AddSingleton<IJwksSource>(sp => new HttpJwksSource(sp.GetRequiredService<IHttpClientFactory>(), url));
        }

        services.AddSingleton(sp => new JwksKeyCache(
            sp.GetRequiredService<IJwksSource>(),
            sp.GetRequiredService<TimeProvider>(),
            options,
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<JwksKeyCache>>()));
    }

    private static void ConfigureInternal(JwtBearerOptions o, InternalValidation validation)
    {
        o.MapInboundClaims = false;
        o.Events = TokenRevocationExtensions.RevocationEvents();
        var algorithms = new List<string>();
        if (validation.Es256)
        {
            algorithms.Add(SecurityAlgorithms.EcdsaSha256);
        }

        if (validation.Settings is not null)
        {
            algorithms.Add(SecurityAlgorithms.HmacSha256);
        }

        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = validation.Issuer,
            ValidateAudience = true,
            ValidAudience = validation.Audience,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidAlgorithms = algorithms,
            ClockSkew = ClockSkew,
            NameClaimType = LabClaims.Subject,
            RoleClaimType = LabClaims.Role,
        };
        if (!validation.Es256)
        {
            o.TokenValidationParameters.IssuerSigningKey = validation.Settings!.Key;
            return;
        }

        o.Events.OnMessageReceived = PrefetchSigningKeyAsync;
        var revocation = o.Events.OnTokenValidated;
        o.Events.OnTokenValidated = async context =>
        {
            if (context.SecurityToken is JsonWebToken { Alg: SecurityAlgorithms.HmacSha256 } && !OnlySharedKeyRoles(context.Principal, validation.SharedKeyRoles))
            {
                context.Fail("With ES256 on, the shared key only signs service tokens.");
                return;
            }

            await revocation(context);
        };
    }

    private static void ResolveFromJwks(IServiceCollection services, string scheme, InternalValidation validation)
    {
        if (validation.Es256)
        {
            services.AddOptions<JwtBearerOptions>(scheme).Configure<JwksKeyCache>((o, cache) =>
                o.TokenValidationParameters.IssuerSigningKeyResolver = (_, token, kid, _) => ResolveSigningKey(token, kid, cache, validation.Settings));
        }
    }

    /// <summary>
    /// Picks the key by the algorithm the header names: an ES256 token only against the JWKS key with its kid, an HS256 token only against the shared key.
    /// So an HS256 token signed with a public key as its secret never meets that public key.
    /// </summary>
    private static IEnumerable<SecurityKey> ResolveSigningKey(SecurityToken token, string? kid, JwksKeyCache cache, AuthSettings? settings) =>
        token is JsonWebToken jwt
            ? jwt.Alg switch
            {
                SecurityAlgorithms.EcdsaSha256 => cache.Find(kid),
                SecurityAlgorithms.HmacSha256 when settings is not null => [settings.Key],
                _ => [],
            }
            : [];

    private static async Task PrefetchSigningKeyAsync(MessageReceivedContext context)
    {
        var cache = context.HttpContext.RequestServices.GetRequiredService<JwksKeyCache>();
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var handler = new JsonWebTokenHandler();
        var raw = header["Bearer ".Length..].Trim();
        if (!handler.CanReadToken(raw))
        {
            return;
        }

        JsonWebToken jwt;
        try
        {
            jwt = handler.ReadJsonWebToken(raw);
        }
        catch (Exception ex) when (ex is ArgumentException or SecurityTokenException)
        {
            return;
        }

        if (jwt.Alg == SecurityAlgorithms.EcdsaSha256)
        {
            await cache.EnsureAsync(string.IsNullOrEmpty(jwt.Kid) ? null : jwt.Kid, context.HttpContext.RequestAborted);
        }
    }

    public static IEndpointConventionBuilder MapJwks(this IEndpointRouteBuilder app) =>
        app.MapGet(JwksPath, (HttpContext http, Es256KeyRing ring) =>
        {
            http.Response.Headers.CacheControl = "public, max-age=300";
            return Results.Text(ring.JwksJson(), "application/json");
        }).AllowAnonymous().ExcludeFromDescription();

    public static WebApplication UseLabAuth(this WebApplication app)
    {
        var open = app.Configuration.RunsOpen(app.Environment);
        if (!open)
        {
            app.UseAuthentication();
        }

        if (!app.Configuration.IsEnabled() && !open)
        {
            app.Logger.LogInformation(
                "No authentication is configured, so this host answers 401 on every route that is not anonymous. Set Auth:SigningKey, Auth:Authority, {JwksUrl} or {Es256Keys} to validate tokens. Only a host that is itself in Development, or a test host with {OpenWhenUnconfigured}=true, runs open.",
                JwksUrlSetting,
                Es256KeyRing.KeysSetting,
                OpenWhenUnconfiguredSetting);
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

/// <summary>
/// The fallback policy also reaches a request that matched none of the app's routes: either no path matched, or the path matched but the
/// method did not, and routing put its own 405 endpoint in place. Neither runs an app handler, so both are let through to the plain 404 or
/// to the 405 with its Allow header. The reasons are HTTP correctness, since those are the true answers, and the contract fuzzer, whose
/// unsupported methods check expects the 405. It is not a defence: letting them through is what lets a scanner tell an existing path from
/// a missing one, where a 401 for everything would hide both. That costs little for the routes a host already lists in its anonymous
/// OpenAPI document, which is every API route of the hosts built on Lab.Web. It is a real disclosure for the routes that document leaves
/// out, the health probes and whatever is marked ExcludeFromDescription, and for a host that publishes no document at all, as the agent
/// tools do: there the 401 against the 404 is what reveals the path. None of those routes relies on its path being unknown. Every request
/// that reached a mapped route is decided by its policy as usual.
/// </summary>
internal sealed class UnmatchedPathPassesThrough : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult) =>
        IsRoutingRejection(context.GetEndpoint()) ? next(context) : _default.HandleAsync(next, context, policy, authorizeResult);

    /// <summary>Routing's own 405 endpoint is a bare endpoint with no metadata; every route the app maps is a route endpoint.</summary>
    private static bool IsRoutingRejection(Endpoint? endpoint) =>
        endpoint is null || (endpoint is not RouteEndpoint && endpoint.Metadata.Count == 0);
}

/// <summary>
/// The only scheme of a host that has no authentication configured and may not run open. It authenticates nobody, so every policy ends in
/// a challenge and the caller gets a 401 whatever token it sends.
/// </summary>
internal sealed class AuthenticatesNobody(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = AuthExtensions.Scheme;
        return Task.CompletedTask;
    }
}
