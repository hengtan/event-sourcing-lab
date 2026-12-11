using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Web;

public sealed record CapacitySettings(int WriteConcurrency, TimeSpan QueueWait)
{
    public static CapacitySettings From(IConfiguration configuration)
    {
        var settings = new CapacitySettings(
            configuration.GetValue("Capacity:WriteConcurrency", 128),
            TimeSpan.FromMilliseconds(configuration.GetValue("Capacity:QueueWaitMs", 1000)));
        if (settings.WriteConcurrency < 1 || settings.QueueWait < TimeSpan.Zero)
        {
            throw new InvalidOperationException("Capacity needs WriteConcurrency >= 1 and QueueWaitMs >= 0.");
        }

        return settings;
    }
}

/// <summary>
/// A bulkhead for writes: at most WriteConcurrency run at once and a caller waits at most QueueWait for a slot.
/// When the event store or the database is slow the slots stay taken, so the next writes get a fast 503 with Retry-After instead of piling up until they time out.
/// </summary>
public sealed class WriteCapacity(CapacitySettings settings) : IDisposable
{
    public const string SaturatedCode = "service_saturated";

    private readonly SemaphoreSlim _slots = new(settings.WriteConcurrency, settings.WriteConcurrency);

    public int Available => _slots.CurrentCount;

    public async Task<bool> TryEnterAsync(CancellationToken ct) => await _slots.WaitAsync(settings.QueueWait, ct);

    public void Exit() => _slots.Release();

    public void Dispose() => _slots.Dispose();

    public static IServiceCollection AddLabWriteCapacity(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(CapacitySettings.From(configuration));
        services.AddSingleton<WriteCapacity>();
        return services;
    }

    public static WebApplication UseLabWriteCapacity(WebApplication app)
    {
        var capacity = app.Services.GetRequiredService<WriteCapacity>();
        app.Use(async (context, next) =>
        {
            if (!LabRateLimiting.IsWrite(context))
            {
                await next();
                return;
            }

            if (!await capacity.TryEnterAsync(context.RequestAborted))
            {
                await LabRateLimiting.Retryable(
                    StatusCodes.Status503ServiceUnavailable, SaturatedCode,
                    "The service is at its write capacity. Retry after the time in the Retry-After header.", 1).ExecuteAsync(context);
                return;
            }

            try
            {
                await next();
            }
            finally
            {
                capacity.Exit();
            }
        });
        return app;
    }
}
