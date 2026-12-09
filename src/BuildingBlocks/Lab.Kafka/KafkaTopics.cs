using Confluent.Kafka;
using Confluent.Kafka.Admin;

namespace Lab.Kafka;

public static class KafkaTopics
{
    /// <summary>Creates the topics if they are missing. A consumer that subscribes to a topic nobody created yet would stall.</summary>
    public static async Task EnsureAsync(string bootstrapServers, params string[] topics)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build();
        try
        {
            await admin.CreateTopicsAsync(topics.Select(t => new TopicSpecification { Name = t, NumPartitions = 1, ReplicationFactor = 1 }));
        }
        catch (CreateTopicsException ex) when (ex.Results.Where(r => r.Error.IsError).All(r => r.Error.Code == ErrorCode.TopicAlreadyExists))
        {
        }
    }
}
