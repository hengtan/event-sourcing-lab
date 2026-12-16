using System.Security.Claims;
using Lab.Auth;
using Lab.Identity.Contracts;
using Lab.SharedKernel;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
            services.AddSingleton<IRefreshTokenStore>(sp => new InMemoryRefreshTokenStore(sp.GetRequiredService<TimeProvider>()));
            services.AddSingleton<IConfirmationTokenStore>(sp => new InMemoryConfirmationTokenStore(sp.GetRequiredService<TimeProvider>()));
            services.AddSingleton<IPasswordResetTokenStore>(sp => new InMemoryPasswordResetTokenStore(sp.GetRequiredService<TimeProvider>()));
            services.AddSingleton<IIssuedAccessTokenStore>(sp => new InMemoryIssuedAccessTokenStore(sp.GetRequiredService<TimeProvider>()));
        }
        else
        {
            var database = configuration["Mongo:Database"] ?? "identity";
            services.AddSingleton<ICustomerStore>(_ => new MongoCustomerStore(new MongoClient(mongo), database));
            services.AddSingleton<IRefreshTokenStore>(_ => new MongoRefreshTokenStore(new MongoClient(mongo), database));
            services.AddSingleton<IConfirmationTokenStore>(_ => new MongoConfirmationTokenStore(new MongoClient(mongo), database));
            services.AddSingleton<IPasswordResetTokenStore>(_ => new MongoPasswordResetTokenStore(new MongoClient(mongo), database));
            services.AddSingleton<IIssuedAccessTokenStore>(_ => new MongoIssuedAccessTokenStore(new MongoClient(mongo), database));
        }

        var passwords = PasswordHashing.From(configuration);
        services.AddSingleton(new HashingGate(PasswordHashing.GateFrom(configuration, passwords.Parameters)));
        services.AddIdentityRateLimiting(configuration);
        var flow = services.AddIdentityEmail(configuration);
        var reset = AccountLifecycle.ResetSettings(configuration);
        services.AddPendingAccountSweeper(configuration, flow);
        var session = TimeSpan.FromMinutes(configuration.GetValue("Auth:SessionMinutes", (int)IdentityService.DefaultSessionLifetime.TotalMinutes));
        if (session < TimeSpan.FromMinutes(1) || session > TimeSpan.FromHours(24))
        {
            throw new InvalidOperationException("Auth:SessionMinutes must be between 1 and 1440.");
        }

        var refresh = TimeSpan.FromHours(configuration.GetValue("Auth:RefreshHours", (int)IdentityService.DefaultRefreshLifetime.TotalHours));
        if (refresh < TimeSpan.FromHours(1) || refresh > TimeSpan.FromHours(720))
        {
            throw new InvalidOperationException("Auth:RefreshHours must be between 1 and 720.");
        }

        services.AddSingleton(sp => new IdentityService(
            sp.GetRequiredService<ICustomerStore>(),
            sp.GetRequiredService<TokenIssuer>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<Lab.Tenancy.TenantCatalog>(),
            session,
            sp.GetRequiredService<IRefreshTokenStore>(),
            refresh,
            sp.GetRequiredService<ILogger<IdentityService>>(),
            sp.GetRequiredService<IEmailSender>(),
            sp.GetRequiredService<IConfirmationTokenStore>(),
            flow,
            passwords,
            sp.GetRequiredService<IPasswordResetTokenStore>(),
            reset,
            sp.GetRequiredService<IIssuedAccessTokenStore>(),
            sp.GetRequiredService<ITokenRevocationStore>(),
            sp.GetRequiredService<HashingGate>()));
    }

    private static void MapEndpoints(WebApplication app)
    {
        var limits = app.Services.GetRequiredService<IdentityRateLimitSettings>();
        if (EmailRegistration.DevOutboxEnabled(app.Configuration))
        {
            MapDevOutbox(app);
        }

        if (app.Services.GetService<Es256KeyRing>() is not null)
        {
            app.MapJwks();
        }

        app.MapPost("/customers", async (RegisterRequest body, IdentityService identity, CancellationToken ct) =>
        {
            var result = await identity.RegisterAsync(body.Email, body.Password, body.Tenant, ct);
            return result.IsFailure && result.Error.Code != IdentityService.EmailTakenCode
                ? result.Error.ToProblem()
                : Results.Accepted(uri: null, new RegistrationAcceptedResponse());
        })
            .WithTags("Identity").WithName("register").AllowAnonymous()
            .RequireAddressRateLimit(IdentityRateLimiting.RegisterPolicy, limits.Register)
            .Produces<RegistrationAcceptedResponse>(StatusCodes.Status202Accepted).ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity).ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/customers/confirm", async (ConfirmEmailRequest body, IdentityService identity, CancellationToken ct) =>
        {
            var result = await identity.ConfirmEmailAsync(body.Token, ct);
            return result.IsFailure ? result.Error.ToProblem() : Results.NoContent();
        })
            .WithTags("Identity").WithName("confirmEmail").AllowAnonymous()
            .RequireAddressRateLimit(IdentityRateLimiting.ConfirmPolicy, limits.Confirm)
            .Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status429TooManyRequests);

        app.MapPost("/customers/confirmation", async (ResendConfirmationRequest body, HttpContext http, IdentityService identity, CancellationToken ct) =>
        {
            var result = await identity.ResendConfirmationAsync(body.Email, ct);
            if (result.IsSuccess)
            {
                return Results.Accepted(uri: null, new RegistrationAcceptedResponse());
            }

            if (result.Error.Code == IdentityService.ConfirmationRateLimitedCode)
            {
                http.Response.Headers.RetryAfter = identity.ResendRetryAfterSeconds(body.Email).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            return result.Error.ToProblem();
        })
            .WithTags("Identity").WithName("resendConfirmation").AllowAnonymous()
            .RequireAddressRateLimit(IdentityRateLimiting.ResendPolicy, limits.Resend)
            .Produces<RegistrationAcceptedResponse>(StatusCodes.Status202Accepted).ProducesProblem(StatusCodes.Status422UnprocessableEntity).ProducesProblem(StatusCodes.Status429TooManyRequests);

        app.MapPost("/customers/password-reset", async (PasswordResetRequest body, HttpContext http, IdentityService identity, CancellationToken ct) =>
        {
            var result = await identity.RequestPasswordResetAsync(body.Email, ct);
            if (result.IsSuccess)
            {
                return Results.Accepted(uri: null, new RegistrationAcceptedResponse());
            }

            if (result.Error.Code == IdentityService.ResetRateLimitedCode)
            {
                http.Response.Headers.RetryAfter = identity.PasswordResetRetryAfterSeconds(body.Email).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            return result.Error.ToProblem();
        })
            .WithTags("Identity").WithName("requestPasswordReset").AllowAnonymous()
            .RequireAddressRateLimit(IdentityRateLimiting.PasswordResetRequestPolicy, limits.PasswordResetRequest)
            .Produces<RegistrationAcceptedResponse>(StatusCodes.Status202Accepted).ProducesProblem(StatusCodes.Status422UnprocessableEntity).ProducesProblem(StatusCodes.Status429TooManyRequests);

        app.MapPost("/customers/password-reset/confirm", async (ResetPasswordRequest body, IdentityService identity, CancellationToken ct) =>
        {
            var result = await identity.ResetPasswordAsync(body.Token, body.NewPassword, ct);
            return result.IsFailure ? result.Error.ToProblem() : Results.NoContent();
        })
            .WithTags("Identity").WithName("resetPassword").AllowAnonymous()
            .RequireAddressRateLimit(IdentityRateLimiting.PasswordResetPolicy, limits.PasswordReset)
            .Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/banks", (IdentityService identity) =>
            Results.Ok(identity.Banks().Select(b => new BankResponse(b.Id, b.Name, b.Currency, b.TimeZone, b.Locale))))
            .WithTags("Identity").WithName("listBanks").AllowAnonymous()
            .Produces<IEnumerable<BankResponse>>();

        app.MapGet("/tenants/{id}/settings", (string id, string? product, ClaimsPrincipal user, IConfiguration configuration, IdentityService identity) =>
            MaySeeTenant(user, configuration, id) && identity.Settings(id, product) is { } s
                ? Results.Ok(new TenantSettingsResponse(s.Id, s.Name, s.Currency, s.TimeZone, s.Locale, s.MaxOperation, s.KycRequired))
                : Error.NotFound("tenant.not_found", $"Tenant '{id}' was not found.").ToProblem())
            .WithTags("Identity").WithName("getTenantSettings").RequireStaff()
            .Produces<TenantSettingsResponse>().ProducesProblem(StatusCodes.Status404NotFound);

        app.MapPost("/sessions", async (LoginRequest body, IdentityService identity, CancellationToken ct) =>
        {
            var result = await identity.LoginAsync(body.Email, body.Password, body.TotpCode, ct);
            return result.IsFailure
                ? result.Error.ToProblem()
                : Results.Ok(ToResponse(result.Value));
        })
            .WithTags("Identity").WithName("login").AllowAnonymous()
            .RequireAddressRateLimit(IdentityRateLimiting.LoginPolicy, limits.Login)
            .Produces<SessionResponse>().ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/sessions/refresh", async (RefreshRequest body, IdentityService identity, CancellationToken ct) =>
        {
            var result = await identity.RefreshAsync(body.RefreshToken, ct);
            return result.IsFailure ? result.Error.ToProblem() : Results.Ok(ToResponse(result.Value));
        })
            .WithTags("Identity").WithName("refreshSession").AllowAnonymous()
            .RequireAddressRateLimit(IdentityRateLimiting.RefreshPolicy, limits.Refresh)
            .Produces<SessionResponse>().ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status429TooManyRequests);

        app.MapDelete("/sessions/current", async (ClaimsPrincipal user, [FromBody] LogoutRequest? body, IdentityService identity, ITokenRevocationStore revocations, CancellationToken ct) =>
        {
            if (!await revocations.RevokeCurrentAsync(user, ct))
            {
                return Error.BusinessRule("session.not_revocable", "This token carries no id or expiry, so it cannot be revoked.").ToProblem();
            }

            if (Guid.TryParse(user.Subject(), out var customerId))
            {
                await identity.RevokeRefreshFamilyAsync(customerId, body?.RefreshToken, ct);
            }

            return Results.NoContent();
        })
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

    private static void MapDevOutbox(WebApplication app)
    {
        app.MapGet("/dev/outbox", (string to, InMemoryEmailSender outbox) =>
            Results.Ok(outbox.To(to).Select(m => new OutboxMessage(m.To, m.Kind.ToString(), m.Subject, m.Body))))
            .AllowAnonymous().ExcludeFromDescription();
        app.MapDelete("/dev/outbox", (InMemoryEmailSender outbox) =>
        {
            outbox.Clear();
            return Results.NoContent();
        }).AllowAnonymous().ExcludeFromDescription();
    }

    private sealed record OutboxMessage(string To, string Kind, string Subject, string Body);

    private static SessionResponse ToResponse(Session session) =>
        new(session.AccessToken, "Bearer", session.ExpiresInSeconds, session.CustomerId, session.TenantId, session.RefreshToken, session.RefreshExpiresInSeconds);

    private static Guid CallerId(HttpContext http) =>
        Guid.TryParse(http.User.Subject(), out var id) ? id : Guid.Empty;

    /// <summary>Staff read only the settings of their own tenant. A platform admin, an admin without a tenant claim, reads any.</summary>
    private static bool MaySeeTenant(ClaimsPrincipal user, IConfiguration configuration, string tenantId) =>
        user.TenantAllows(configuration, tenantId) || (user.Tenant() is null && user.IsInRole(LabRoles.Admin));
}
