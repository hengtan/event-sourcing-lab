using Confluent.Kafka;
using Confluent.Kafka.Admin;

namespace Lab.Kafka;

public static class KafkaTopics
{
    private const int AdminAttempts = 6;

    /// <summary>
    /// Creates the topics if they are missing. A consumer that subscribes to a topic nobody created yet would stall.
    /// </summary>
    public static Task EnsureAsync(string bootstrapServers, params string[] topics) =>
        WithAdminAsync(bootstrapServers, async admin =>
        {
            try
            {
                await admin.CreateTopicsAsync(topics.Select(t => new TopicSpecification { Name = t, NumPartitions = 1, ReplicationFactor = 1 }));
            }
            catch (CreateTopicsException ex) when (ex.Results.Where(r => r.Error.IsError).All(r => r.Error.Code == ErrorCode.TopicAlreadyExists))
            {
            }
        });

    public static Task DeleteAsync(string bootstrapServers, params string[] topics) =>
        WithAdminAsync(bootstrapServers, admin =>
            DeleteIgnoringMissingAsync(admin, topics.SelectMany(t => new[] { t, KafkaConsumerOptions.DeadLetterTopicFor(t) }).Distinct(StringComparer.Ordinal)));

    /// <summary>
    /// Deletes every topic starting with the prefix and re-checks until none is left, because a consumer that was
    /// still subscribed can auto-create a topic again right after it is removed.
    /// </summary>
    public static Task DeleteByPrefixAsync(string bootstrapServers, string prefix, int maxRounds = 4) =>
        WithAdminAsync(bootstrapServers, async admin =>
        {
            for (var round = 0; round < maxRounds; round++)
            {
                var topics = admin.GetMetadata(TimeSpan.FromSeconds(5)).Topics
                    .Select(t => t.Topic).Where(t => t.StartsWith(prefix, StringComparison.Ordinal)).ToList();
                if (topics.Count == 0)
                {
                    return;
                }

                await DeleteIgnoringMissingAsync(admin, topics);
                await Task.Delay(TimeSpan.FromSeconds(1.5));
            }
        });

    /// <summary>
    /// A broker that accepts the connection before it can answer makes an admin call fail with "broker handle destroyed".
    /// Every admin operation goes through here, so each attempt uses a fresh client and none of them is left without the retry.
    /// </summary>
    private static async Task WithAdminAsync(string bootstrapServers, Func<IAdminClient, Task> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build();
                await action(admin);
                return;
            }
            catch (KafkaException) when (attempt < AdminAttempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt));
            }
        }
    }

    private static async Task DeleteIgnoringMissingAsync(IAdminClient admin, IEnumerable<string> topics)
    {
        try
        {
            await admin.DeleteTopicsAsync(topics);
        }
        catch (DeleteTopicsException ex) when (ex.Results.Where(r => r.Error.IsError).All(r => r.Error.Code == ErrorCode.UnknownTopicOrPart))
        {
        }
    }
}
