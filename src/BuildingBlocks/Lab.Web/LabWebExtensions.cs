using Lab.Auth;
using Lab.Auth.Mongo;
using Lab.SharedKernel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Web;

public static class LabWebExtensions
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";
    public const string CorrelationIdHeader = "X-Correlation-Id";
    public const string DefaultFrontOrigin = "http://localhost:5173";
    private const string CorsPolicy = "frontend";

    public static IServiceCollection AddLabWeb(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var origins = configuration.GetSection("Cors:Origins").Get<string[]>() is { Length: > 0 } configured ? configured : [DefaultFrontOrigin];

        services.AddLabTracing(configuration);
        services.AddLabLogging(configuration);
        services.AddProblemDetails();
        services.AddExceptionHandler<StoreOutcomeUnknownHandler>();
        services.AddExceptionHandler<BadRequestExceptionHandler>();
        services.AddExceptionHandler<UnhandledExceptionHandler>();
        services.AddLabOpenApi();
        if (configuration.IsEnabled())
        {
            services.AddMongoTokenRevocation(configuration);
        }

        services.AddLabAuth(configuration, environment);
        services.AddLabProblemResponses();
        services.AddLabStreams(configuration);
        services.AddLabRateLimiting(configuration);
        WriteCapacity.AddLabWriteCapacity(services, configuration);
        var catalog = Lab.Tenancy.TenantCatalog.From(configuration);
        services.AddSingleton(catalog);
        services.AddLabTenantQuota(configuration, catalog);
        services.AddHealthChecks();
        services.AddShutdownDrain(configuration);
        if (!CorsDisabled(configuration))
        {
            services.AddCors(o => o.AddPolicy(CorsPolicy, p => p
                .WithOrigins(origins)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .WithExposedHeaders(CorrelationIdHeader, "Location", IdempotencyScope.ReplayedHeader)));
        }

        services.AddSingleton(TimeProvider.System);
        return services;
    }

    public static WebApplication UseLabWeb(this WebApplication app, Action<WebApplication>? beforeAuth = null)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Lab.Web");
        var requests = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(LabLogging.RequestCategory);
        app.UseExceptionHandler();
        app.UseFrameworkProblems();
        app.UseLabForwardedHeaders();
        if (!CorsDisabled(app.Configuration))
        {
            app.UseCors(CorsPolicy);
        }

        app.Use(async (context, next) =>
        {
            var id = CorrelationContext.Accept(context.Request.Headers[CorrelationIdHeader].FirstOrDefault());
            context.Items[CorrelationIdHeader] = id;
            context.Response.Headers[CorrelationIdHeader] = id;
            System.Diagnostics.Activity.Current?.SetTag("correlation_id", id);
            using var idempotency = IdempotencyScope.Begin();
            context.Response.OnStarting(() =>
            {
                if (idempotency.Replayed)
                {
                    context.Response.Headers[IdempotencyScope.ReplayedHeader] = "true";
                }

                return Task.CompletedTask;
            });
            using var scope = CorrelationContext.Begin(id);
            using var logScope = logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = id });
            var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            var threw = true;
            try
            {
                await next();
                threw = false;
            }
            finally
            {
                LabLogging.Completed(requests, context, id, startedAt, threw);
            }
        });
        beforeAuth?.Invoke(app);
        app.UseLabAuth();
        app.Use((context, next) =>
        {
            IdempotencyScope.OwnedBy(context.User.Tenant() ?? TenantContext.Default, context.User.Subject() ?? "anonymous");
            return next();
        });
        LabRateLimiting.UseLabRateLimiting(app);
        LabTenantQuota.UseLabTenantQuota(app);
        WriteCapacity.UseLabWriteCapacity(app);
        app.MapOpenApi().AllowAnonymous();
        app.MapHealthEndpoints();
        return app;
    }

    public static bool CorsDisabled(IConfiguration configuration) => configuration.GetValue("Cors:Disabled", false);

    public static string CorrelationId(this HttpContext context) =>
        context.Items[CorrelationIdHeader] as string ?? string.Empty;

    /// <summary>Null when the header is absent. A present header that is not a non-negative integer is a 400 for the caller to fix.</summary>
    public static Result<long?> MinRevision(this HttpRequest request)
    {
        var values = request.Headers[OpenApiConventions.MinRevisionHeader];
        if (values.Count == 0)
        {
            return (long?)null;
        }

        return values.Count == 1 && long.TryParse(values[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var revision)
            ? revision
            : Error.Validation("read.invalid_min_revision", $"{OpenApiConventions.MinRevisionHeader} must be a single non-negative integer.");
    }

    public static bool TryGetIdempotencyKey(this HttpRequest request, out string key)
    {
        key = request.Headers[IdempotencyKeyHeader].FirstOrDefault() ?? string.Empty;
        return key.Length is > 0 and <= 128;
    }

    public static IResult MissingIdempotencyKey() =>
        Results.Problem(
            title: "Idempotency-Key header is required",
            detail: $"Send a unique '{IdempotencyKeyHeader}' (up to 128 characters) on every write.",
            statusCode: StatusCodes.Status400BadRequest);

    public static IResult ToProblem(this Error error, int statusCode) =>
        Results.Problem(title: error.Code, detail: error.Message, statusCode: statusCode);

    public static IResult ToProblem(this Error error) =>
        error.RetryAfter is { } wait
            ? LabRateLimiting.Retryable(StatusOf(error), error.Code, error.Message, Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)))
            : Results.Problem(title: error.Code, detail: error.Message, statusCode: StatusOf(error));

    private static int StatusOf(Error error) =>
        error.Type switch
        {
            ErrorType.Validation => StatusCodes.Status400BadRequest,
            ErrorType.NotFound => StatusCodes.Status404NotFound,
            ErrorType.Conflict => StatusCodes.Status409Conflict,
            ErrorType.BusinessRule => StatusCodes.Status422UnprocessableEntity,
            ErrorType.Unauthorized => StatusCodes.Status401Unauthorized,
            ErrorType.Forbidden => StatusCodes.Status403Forbidden,
            ErrorType.TooManyRequests => StatusCodes.Status429TooManyRequests,
            ErrorType.Unavailable => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status500InternalServerError,
        };
}
