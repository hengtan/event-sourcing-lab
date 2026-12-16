using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Web;

/// <summary>Hooks for a test (or an operator) to reshape a service without touching its code.</summary>
public sealed record HostOverrides(
    IReadOnlyDictionary<string, string?>? Config = null,
    Action<IWebHostBuilder>? WebHost = null,
    Action<IServiceCollection>? Services = null);

/// <summary>One way to build every service host, so each Program.cs is a single line and tests can start any service in-process.</summary>
public static class ServiceHost
{
    public static WebApplication Build(
        string[] args,
        Action<IServiceCollection, IConfiguration> services,
        Action<WebApplication> endpoints,
        HostOverrides? overrides = null,
        Action<WebApplication>? beforeAuth = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        if (overrides?.Config is { } config)
        {
            builder.Configuration.AddInMemoryCollection(config);
        }

        overrides?.WebHost?.Invoke(builder.WebHost);
        builder.Services.AddLabWeb(builder.Configuration, builder.Environment);
        services(builder.Services, builder.Configuration);
        overrides?.Services?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseLabWeb(beforeAuth);
        endpoints(app);
        return app;
    }
}
