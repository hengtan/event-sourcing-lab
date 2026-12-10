using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Kafka;

public sealed class KafkaTopicInitializer(string bootstrapServers, string[] topics, ILogger<KafkaTopicInitializer> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (topics.Length == 0)
        {
            return;
        }

        await Task.Yield();
        try
        {
            await KafkaTopics.EnsureAsync(bootstrapServers, KafkaTopicSettings.FromEnvironment(logger), topics).WaitAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (KafkaException ex)
        {
            logger.LogWarning(ex, "Could not set the partitions of {Topics}.", string.Join(",", topics));
        }
    }
}
