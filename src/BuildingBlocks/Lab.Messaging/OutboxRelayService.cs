using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Messaging;

public sealed record OutboxRelayOptions(TimeSpan PollInterval, int BatchSize)
{
    public static OutboxRelayOptions Default { get; } = new(TimeSpan.FromMilliseconds(250), 100);
}

/// <summary>Drains the outbox in the background. A failed publish leaves the row pending and is retried on the next tick.</summary>
public sealed class OutboxRelayService(
    OutboxProcessor processor, OutboxRelayOptions options, ILogger<OutboxRelayService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var published = 0;
            try
            {
                published = await processor.ProcessBatchAsync(options.BatchSize, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LabMetrics.OutboxRelayFailed();
                logger.LogError(ex, "Outbox relay failed; the pending rows stay and are retried.");
            }

            try
            {
                await processor.RefreshBacklogAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not read the outbox backlog.");
            }

            if (published == 0)
            {
                try
                {
                    await Task.Delay(options.PollInterval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}

public static class MessagingServiceCollectionExtensions
{
    public static IServiceCollection AddOutboxRelay(this IServiceCollection services, OutboxRelayOptions? options = null) =>
        services
            .AddSingleton(options ?? OutboxRelayOptions.Default)
            .AddSingleton<OutboxProcessor>()
            .AddHostedService<OutboxRelayService>();
}
