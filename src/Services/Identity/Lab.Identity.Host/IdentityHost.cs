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

        services.AddSingleton<IdentityService>();
    }

    private static void MapEndpoints(WebApplication app)
    {
        app.MapPost("/customers", async (RegisterRequest body, IdentityService identity, CancellationToken ct) =>
        {
            var result = await identity.RegisterAsync(body.Email, body.Password, ct);
            return result.IsFailure ? result.Error.ToProblem() : Results.Created($"/me", new RegisteredResponse(result.Value));
        })
            .WithTags("Identity").WithName("register")
            .Produces<RegisteredResponse>(StatusCodes.Status201Created).ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status409Conflict);

        app.MapPost("/sessions", async (LoginRequest body, IdentityService identity, CancellationToken ct) =>
        {
            var result = await identity.LoginAsync(body.Email, body.Password, body.TotpCode, ct);
            return result.IsFailure
                ? result.Error.ToProblem()
                : Results.Ok(new SessionResponse(result.Value.AccessToken, "Bearer", result.Value.ExpiresInSeconds, result.Value.CustomerId));
        })
            .WithTags("Identity").WithName("login")
            .Produces<SessionResponse>().ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status429TooManyRequests);

        app.MapGet("/me", async (HttpContext http, IdentityService identity, CancellationToken ct) =>
        {
            var result = await identity.GetAsync(CallerId(http), ct);
            return result.IsFailure ? result.Error.ToProblem() : Results.Ok(new ProfileResponse(result.Value.Id, result.Value.Email, result.Value.TotpEnabled));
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
