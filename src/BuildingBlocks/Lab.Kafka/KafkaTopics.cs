using Confluent.Kafka;
using Confluent.Kafka.Admin;

namespace Lab.Kafka;

public static class KafkaTopics
{
    /// <summary>
    /// Creates the topics if they are missing. A consumer that subscribes to a topic nobody created yet would stall.
    /// A broker that accepts the connection before it can answer makes the first admin call fail, so each attempt uses a fresh client.
    /// </summary>
    public static async Task EnsureAsync(string bootstrapServers, params string[] topics)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build();
                await admin.CreateTopicsAsync(topics.Select(t => new TopicSpecification { Name = t, NumPartitions = 1, ReplicationFactor = 1 }));
                return;
            }
            catch (CreateTopicsException ex) when (ex.Results.Where(r => r.Error.IsError).All(r => r.Error.Code == ErrorCode.TopicAlreadyExists))
            {
                return;
            }
            catch (KafkaException) when (attempt < EnsureAttempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt));
            }
        }
    }

    private const int EnsureAttempts = 6;

    public static async Task DeleteAsync(string bootstrapServers, params string[] topics)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build();
        try
        {
            await admin.DeleteTopicsAsync(topics.SelectMany(t => new[] { t, KafkaConsumerOptions.DeadLetterTopicFor(t) }));
        }
        catch (DeleteTopicsException ex) when (ex.Results.Where(r => r.Error.IsError).All(r => r.Error.Code == ErrorCode.UnknownTopicOrPart))
        {
        }
    }

    /// <summary>
    /// Deletes every topic starting with the prefix and re-checks until none is left, because a consumer that was
    /// still subscribed can auto-create a topic again right after it is removed.
    /// </summary>
    public static async Task DeleteByPrefixAsync(string bootstrapServers, string prefix, int maxRounds = 4)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build();
        for (var round = 0; round < maxRounds; round++)
        {
            var topics = admin.GetMetadata(TimeSpan.FromSeconds(5)).Topics
                .Select(t => t.Topic).Where(t => t.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            if (topics.Count == 0)
            {
                return;
            }

            try
            {
                await admin.DeleteTopicsAsync(topics);
            }
            catch (DeleteTopicsException ex) when (ex.Results.Where(r => r.Error.IsError).All(r => r.Error.Code == ErrorCode.UnknownTopicOrPart))
            {
            }

            await Task.Delay(TimeSpan.FromSeconds(1.5));
        }
    }
}
