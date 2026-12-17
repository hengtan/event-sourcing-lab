using Lab.Bff;
using Lab.Bff.Contracts;
using Lab.SharedKernel;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Lab.Bff.Host;

public static class BffHost
{
    public const string SessionKeyKey = "Bff:SessionKey";

    private static readonly string[] ProxiedMethods = ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS", "TRACE"];

    public static WebApplication Build(string[] args, HostOverrides? overrides = null) =>
        ServiceHost.Build(args, Register, MapEndpoints, WithoutCors(overrides), BeforeAuth);

    private static HostOverrides WithoutCors(HostOverrides? overrides)
    {
        var config = new Dictionary<string, string?>(overrides?.Config ?? new Dictionary<string, string?>()) { ["Cors:Disabled"] = "true" };
        return (overrides ?? new HostOverrides()) with { Config = config };
    }

    public static BffSettings SettingsFrom(IConfiguration configuration)
    {
        var idle = TimeSpan.FromMinutes(configuration.GetValue("Bff:IdleMinutes", (int)BffSettings.DefaultIdleTimeout.TotalMinutes));
        if (idle < TimeSpan.FromMinutes(1) || idle > TimeSpan.FromHours(24))
        {
            throw new InvalidOperationException("Bff:IdleMinutes must be between 1 and 1440.");
        }

        var absolute = TimeSpan.FromHours(configuration.GetValue("Bff:AbsoluteHours", (int)BffSettings.DefaultAbsoluteLifetime.TotalHours));
        if (absolute < TimeSpan.FromHours(1) || absolute > TimeSpan.FromHours(720))
        {
            throw new InvalidOperationException("Bff:AbsoluteHours must be between 1 and 720.");
        }

        var lead = TimeSpan.FromSeconds(configuration.GetValue("Bff:RefreshLeadSeconds", (int)BffSettings.DefaultRefreshLead.TotalSeconds));
        if (lead < TimeSpan.FromSeconds(1) || lead > TimeSpan.FromMinutes(10))
        {
            throw new InvalidOperationException("Bff:RefreshLeadSeconds must be between 1 and 600.");
        }

        var origins = configuration.GetSection("Bff:AllowedOrigins").Get<string[]>() is { Length: > 0 } configured ? configured : [LabWebExtensions.DefaultFrontOrigin];
        var body = configuration.GetValue("Bff:MaxRequestBodyBytes", BffSettings.DefaultMaxRequestBodyBytes);
        if (body is < 1024 or > 32 * 1024 * 1024)
        {
            throw new InvalidOperationException("Bff:MaxRequestBodyBytes must be between 1024 and 33554432.");
        }

        return new BffSettings(idle, absolute, lead, configuration.GetValue("Bff:SecureCookies", true), origins, body, TimeSpan.FromSeconds(configuration.GetValue("Bff:UpstreamTimeoutSeconds", 30)));
    }

    private static void Register(IServiceCollection services, IConfiguration configuration)
    {
        var settings = SettingsFrom(configuration);
        var cipher = new SessionCipher(configuration[SessionKeyKey] ?? string.Empty);
        services.AddSingleton(settings);
        services.AddSingleton(cipher);
        services.AddSingleton<SessionCodec>();
        services.AddSingleton(new CsrfPolicy(settings.AllowedOrigins));

        var redis = configuration["Redis:ConnectionString"];
        if (string.IsNullOrWhiteSpace(redis))
        {
            services.AddSingleton<ISessionStore>(sp => new InMemorySessionStore(sp.GetRequiredService<SessionCodec>(), sp.GetRequiredService<TimeProvider>()));
        }
        else
        {
            services.AddSingleton<IConnectionMultiplexer>(_ =>
            {
                var options = ConfigurationOptions.Parse(redis);
                options.AbortOnConnectFail = false;
                options.ConnectTimeout = 2000;
                options.SyncTimeout = 1000;
                options.AsyncTimeout = 1000;
                return ConnectionMultiplexer.Connect(options);
            });
            services.AddSingleton<ISessionStore>(sp => new RedisSessionStore(sp.GetRequiredService<IConnectionMultiplexer>(), sp.GetRequiredService<SessionCodec>()));
        }

        services.AddSingleton<UpstreamMap>();
        services.AddHttpClient(HttpIdentityGateway.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                AutomaticDecompression = System.Net.DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            })
            .AddCorrelationPropagation();
        var identityTimeout = TimeSpan.FromSeconds(configuration.GetValue("Bff:IdentityTimeoutSeconds", 5));
        services.AddSingleton<IIdentityGateway>(sp => new HttpIdentityGateway(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<UpstreamMap>(), identityTimeout));
        services.AddSingleton<SessionService>();
        services.AddSingleton<SessionCookie>();
        services.AddSingleton<BffProxy>();
    }

    private static void BeforeAuth(WebApplication app)
    {
        var csrf = app.Services.GetRequiredService<CsrfPolicy>();
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            if (path.StartsWithSegments("/bff", StringComparison.Ordinal) || path.StartsWithSegments("/api", StringComparison.Ordinal))
            {
                var verdict = csrf.Check(
                    context.Request.Method,
                    context.Request.Headers[CsrfPolicy.HeaderName].FirstOrDefault(),
                    context.Request.Headers.Origin.FirstOrDefault(),
                    context.Request.Headers.Referer.FirstOrDefault());
                if (verdict != CsrfVerdict.Allowed)
                {
                    LabMetrics.BffCsrfRejected(verdict == CsrfVerdict.MissingHeader ? "header" : "origin");
                    await Error.Forbidden(CsrfPolicy.RejectedCode, verdict == CsrfVerdict.MissingHeader
                        ? $"Unsafe requests must carry the {CsrfPolicy.HeaderName}: {CsrfPolicy.HeaderValue} header."
                        : "The request does not come from an allowed origin.").ToProblem().ExecuteAsync(context);
                    return;
                }
            }

            try
            {
                await next();
            }
            catch (SessionStoreUnavailableException ex) when (!context.Response.HasStarted)
            {
                app.Logger.LogError(ex, "The session store is unreachable; the request was refused.");
                await BffProblems.StoreUnavailable().ExecuteAsync(context);
            }
        });
    }

    private static void MapEndpoints(WebApplication app)
    {
        app.MapPost("/bff/session", async (BffLoginRequest body, HttpContext http, SessionService sessions, SessionCookie cookie, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Email) || string.IsNullOrEmpty(body.Password))
            {
                return Error.Validation(BffProblems.InvalidRequestCode, "Send the e-mail and the password.").ToProblem();
            }

            var login = await sessions.LoginAsync(body.Email, body.Password, body.TotpCode, ClientOf(http), cookie.Read(http), ct);
            if (login.Session is not { } session)
            {
                return BffProblems.Refusal(login.Refusal ?? new IdentityRefusal(503, null, 1));
            }

            cookie.Issue(http, session.Id);
            NoStore(http);
            return Results.Ok(Profile(session));
        })
            .WithTags("Bff").WithName("bffLogin").AllowAnonymous()
            .Produces<BffSessionResponse>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status429TooManyRequests).ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/bff/session", async (HttpContext http, SessionService sessions, SessionCookie cookie, CancellationToken ct) =>
        {
            var current = await sessions.ResolveAsync(cookie.Read(http), ct);
            if (current.IsFailure)
            {
                return Unauthenticated(http, cookie, current.Error);
            }

            var fresh = await sessions.EnsureFreshAsync(current.Value, null, ClientOf(http), ct);
            if (fresh.IsFailure)
            {
                return Unauthenticated(http, cookie, fresh.Error);
            }

            NoStore(http);
            return Results.Ok(Profile(fresh.Value));
        })
            .WithTags("Bff").WithName("bffGetSession").AllowAnonymous()
            .Produces<BffSessionResponse>().ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        app.MapDelete("/bff/session", async (HttpContext http, SessionService sessions, SessionCookie cookie, CancellationToken ct) =>
        {
            var current = await sessions.ResolveAsync(cookie.Read(http), ct);
            if (current.IsSuccess)
            {
                await sessions.LogoutAsync(current.Value, ClientOf(http), ct);
            }

            cookie.Clear(http);
            NoStore(http);
            return Results.NoContent();
        })
            .WithTags("Bff").WithName("bffLogout").AllowAnonymous()
            .Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        app.MapMethods("/api/{service}/{**path}", ProxiedMethods, (HttpContext http, string service, string? path, BffProxy proxy) => proxy.HandleAsync(http, service, path))
            .WithMetadata(new WritesOnUnsafeMethods())
            .AllowAnonymous()
            .ExcludeFromDescription();
    }

    private static IResult Unauthenticated(HttpContext http, SessionCookie cookie, Error error)
    {
        if (error.Code == SessionService.ExpiredCode)
        {
            cookie.Clear(http);
        }

        NoStore(http);
        return BffProblems.Of(error);
    }

    private static void NoStore(HttpContext http) => http.Response.Headers.CacheControl = "no-store";

    private static string? ClientOf(HttpContext http) =>
        http.Connection.RemoteIpAddress is { } ip ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString() : null;

    private static BffSessionResponse Profile(SessionRecord session) => new(session.CustomerId, session.TenantId, session.Email, session.Roles, session.ExpiresAt);
}
