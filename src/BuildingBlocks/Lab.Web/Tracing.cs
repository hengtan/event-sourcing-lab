using System.Reflection;
using Lab.SharedKernel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Lab.Web;

public static class Tracing
{
    public const string EndpointKey = "Otel:Endpoint";

    /// <summary>
    /// Registers spans for incoming and outgoing HTTP plus everything from <see cref="LabTelemetry"/>. Nothing leaves the process
    /// unless <c>Otel:Endpoint</c> is set, so tests and a bare <c>dotnet run</c> pay no export cost.
    /// </summary>
    public static IServiceCollection AddLabTracing(this IServiceCollection services, IConfiguration configuration)
    {
        var endpoint = configuration[EndpointKey];
        var name = configuration["Otel:ServiceName"] ?? Assembly.GetEntryAssembly()?.GetName().Name ?? "lab";

        services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(name))
            .WithTracing(t =>
            {
                t.AddSource(LabTelemetry.SourceName)
                    .AddAspNetCoreInstrumentation(o => o.Filter = c => !c.Request.Path.StartsWithSegments("/health"))
                    .AddHttpClientInstrumentation();
                if (!string.IsNullOrWhiteSpace(endpoint))
                {
                    t.AddOtlpExporter(o => o.Endpoint = new Uri(endpoint));
                }
            });
        return services;
    }
}
