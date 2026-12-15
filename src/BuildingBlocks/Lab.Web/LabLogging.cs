using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;

namespace Lab.Web;

public static partial class LabLogging
{
    public const string FormatterKey = "Logging:Console:FormatterName";
    public const string ContainerKey = "DOTNET_RUNNING_IN_CONTAINER";
    public const string RequestCategory = "Lab.Web.Requests";
    public const string Unmatched = "unmatched";

    /// <summary>
    /// A service running in a container writes one JSON object per line with its logging scopes, so a log shipper can index it and the
    /// correlation id travels in every line. An explicit <c>Logging:Console:FormatterName</c> always wins, and a bare <c>dotnet run</c>
    /// keeps the readable console format.
    /// </summary>
    public static bool WritesJson(IConfiguration configuration) =>
        string.IsNullOrWhiteSpace(configuration[FormatterKey])
        && string.Equals(configuration[ContainerKey], "true", StringComparison.OrdinalIgnoreCase);

    public static IServiceCollection AddLabLogging(this IServiceCollection services, IConfiguration configuration)
    {
        if (WritesJson(configuration))
        {
            services.AddLogging(logging => logging.AddJsonConsole(o =>
            {
                o.IncludeScopes = true;
                o.UseUtcTimestamp = true;
                o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
            }));
        }

        return services;
    }

    /// <summary>The route template, never the raw path, so account and order ids stay out of the message and its fields.</summary>
    public static string RouteOf(HttpContext context) =>
        context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { } template } ? template : Unmatched;

    public static bool IsProbe(HttpContext context) => context.Request.Path.StartsWithSegments("/health");

    internal static void Completed(ILogger logger, HttpContext context, string correlationId, long startedAt, bool threw)
    {
        if (IsProbe(context))
        {
            return;
        }

        var status = threw ? StatusCodes.Status500InternalServerError : context.Response.StatusCode;
        RequestCompleted(logger, context.Request.Method, RouteOf(context), status,
            (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds, correlationId);
    }

    [LoggerMessage(EventId = 2001, Level = LogLevel.Information,
        Message = "HTTP {Method} {Route} answered {StatusCode} in {ElapsedMs} ms (correlation {CorrelationId})")]
    private static partial void RequestCompleted(ILogger logger, string method, string route, int statusCode, long elapsedMs, string correlationId);
}
