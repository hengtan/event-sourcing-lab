using Lab.Messaging;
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
        await BrokerEnsure.UntilAsync(
            _ => KafkaTopics.EnsureAsync(bootstrapServers, KafkaTopicSettings.FromEnvironment(logger), topics),
            $"Ensuring the topics {string.Join(",", topics)}", logger, stoppingToken);
    }
}
