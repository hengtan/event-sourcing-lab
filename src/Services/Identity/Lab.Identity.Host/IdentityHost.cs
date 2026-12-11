using System.Security.Claims;
using Lab.Auth;
using Lab.Identity.Contracts;
using Lab.SharedKernel;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace Lab.Identity.Host;

public static class IdentityHost
{
    public static WebApplication Build(string[] args, HostOverrides? overrides = null) => ServiceHost.Build(args, Register, MapEndpoints, overrides);

    private static void Register(IServiceCollection services, IConfiguration configuration)
    {
        _ = AuthExtensions.SettingsFrom(configuration) ?? throw new InvalidOperationException("Auth:SigningKey is required: the identity service never runs unsigned.");

        var mongo = configuration["Mongo:ConnectionString"];
        if (string.IsNullOrWhiteSpace(mongo))
        {
            services.AddSingleton<ICustomerStore, InMemoryCustomerStore>();
        }
        else
        {
            services.AddSingleton<ICustomerStore>(_ => new MongoCustomerStore(new MongoClient(mongo), configuration["Mongo:Database"] ?? "identity"));
        }

        services.AddIdentityRateLimiting(configuration);
        var session = TimeSpan.FromMinutes(configuration.GetValue("Auth:SessionMinutes", (int)IdentityService.DefaultSessionLifetime.TotalMinutes));
        if (session < TimeSpan.FromMinutes(1) || session > TimeSpan.FromHours(24))
        {
            throw new InvalidOperationException("Auth:SessionMinutes must be between 1 and 1440.");
        }

        services.AddSingleton(sp => new IdentityService(
            sp.GetRequiredService<ICustomerStore>(), sp.GetRequiredService<TokenIssuer>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<Lab.Tenancy.TenantCatalog>(), session));
    }

    private static void MapEndpoints(WebApplication app)
    {
        app.MapPost("/customers", async (RegisterRequest body, IdentityService identity, CancellationToken ct) =>
        {
            var result = await identity.RegisterAsync(body.Email, body.Password, body.Tenant, ct);
            return result.IsFailure && result.Error.Code != IdentityService.EmailTakenCode
                ? result.Error.ToProblem()
                : Results.Accepted(uri: null, new RegistrationAcceptedResponse());
        })
            .WithTags("Identity").WithName("register")
            .RequireRateLimiting(IdentityRateLimiting.RegisterPolicy)
            .Produces<RegistrationAcceptedResponse>(StatusCodes.Status202Accepted).ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity).ProducesProblem(StatusCodes.Status429TooManyRequests);

        app.MapGet("/banks", (IdentityService identity) =>
            Results.Ok(identity.Banks().Select(b => new BankResponse(b.Id, b.Name, b.Currency, b.TimeZone, b.Locale))))
            .WithTags("Identity").WithName("listBanks")
            .Produces<IEnumerable<BankResponse>>();

        app.MapGet("/tenants/{id}/settings", (string id, string? product, IdentityService identity) =>
            identity.Settings(id, product) is { } s
                ? Results.Ok(new TenantSettingsResponse(s.Id, s.Name, s.Currency, s.TimeZone, s.Locale, s.MaxOperation, s.KycRequired))
                : Error.NotFound("tenant.not_found", $"Tenant '{id}' was not found.").ToProblem())
            .WithTags("Identity").WithName("getTenantSettings").RequireStaff()
            .Produces<TenantSettingsResponse>().ProducesProblem(StatusCodes.Status404NotFound);

        app.MapPost("/sessions", async (LoginRequest body, IdentityService identity, CancellationToken ct) =>
        {
            var result = await identity.LoginAsync(body.Email, body.Password, body.TotpCode, ct);
            return result.IsFailure
                ? result.Error.ToProblem()
                : Results.Ok(new SessionResponse(result.Value.AccessToken, "Bearer", result.Value.ExpiresInSeconds, result.Value.CustomerId, result.Value.TenantId));
        })
            .WithTags("Identity").WithName("login")
            .RequireRateLimiting(IdentityRateLimiting.LoginPolicy)
            .Produces<SessionResponse>().ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status429TooManyRequests);

        app.MapDelete("/sessions/current", async (ClaimsPrincipal user, ITokenRevocationStore revocations, CancellationToken ct) =>
            await revocations.RevokeCurrentAsync(user, ct)
                ? Results.NoContent()
                : Error.BusinessRule("session.not_revocable", "This token carries no id or expiry, so it cannot be revoked.").ToProblem())
            .WithTags("Identity").WithName("logout").RequireCustomer().WithMetadata(new AllowRevokedToken())
            .Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        app.MapGet("/me", async (HttpContext http, IdentityService identity, CancellationToken ct) =>
        {
            var result = await identity.GetAsync(CallerId(http), ct);
            return result.IsFailure ? result.Error.ToProblem() : Results.Ok(new ProfileResponse(result.Value.Id, result.Value.Email, result.Value.TotpEnabled, result.Value.TenantId));
        })
            .WithTags("Identity").WithName("getProfile").RequireCustomer()
            .Produces<ProfileResponse>().ProducesProblem(StatusCodes.Status404NotFound);

        app.MapPost("/me/totp", async (HttpContext http, IdentityService identity, CancellationToken ct) =>
        {
            var result = await identity.EnrollTotpAsync(CallerId(http), ct);
            return result.IsFailure ? result.Error.ToProblem() : Results.Ok(new TotpEnrollmentResponse(result.Value.Secret, result.Value.OtpauthUri));
        })
            .WithTags("Identity").WithName("enrollTotp").RequireCustomer()
            .Produces<TotpEnrollmentResponse>().ProducesProblem(StatusCodes.Status409Conflict);

        app.MapPost("/me/totp/confirm", async (HttpContext http, TotpConfirmRequest body, IdentityService identity, CancellationToken ct) =>
        {
            var result = await identity.ConfirmTotpAsync(CallerId(http), body.Code, ct);
            return result.IsFailure ? result.Error.ToProblem() : Results.NoContent();
        })
            .WithTags("Identity").WithName("confirmTotp").RequireCustomer()
            .Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status400BadRequest);
    }

    private static Guid CallerId(HttpContext http) =>
        Guid.TryParse(http.User.Subject(), out var id) ? id : Guid.Empty;
}
