using System.Reflection;
using Lab.SharedKernel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Lab.Web;

public static class Tracing
{
    public const string EndpointKey = "Otel:Endpoint";
    public const string MetricsEndpointKey = "Otel:MetricsEndpoint";

    /// <summary>
    /// Registers spans and metrics for incoming and outgoing HTTP plus everything from <see cref="LabTelemetry"/> and
    /// <see cref="LabMetrics"/>. Nothing leaves the process unless <c>Otel:Endpoint</c> (traces) or <c>Otel:MetricsEndpoint</c>
    /// (metrics) is set, so tests and a bare <c>dotnet run</c> pay no export cost.
    /// </summary>
    public static IServiceCollection AddLabTracing(this IServiceCollection services, IConfiguration configuration)
    {
        var endpoint = configuration[EndpointKey];
        var metricsEndpoint = configuration[MetricsEndpointKey];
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
            })
            .WithMetrics(m =>
            {
                m.AddMeter(LabMetrics.MeterName)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation();
                if (!string.IsNullOrWhiteSpace(metricsEndpoint))
                {
                    m.AddOtlpExporter((o, reader) =>
                    {
                        o.Endpoint = new Uri(metricsEndpoint);
                        o.Protocol = OtlpExportProtocol.HttpProtobuf;
                        reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = 10_000;
                    });
                }
            });
        return services;
    }
}
