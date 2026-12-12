using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Logging;

namespace Lab.Kafka;

public sealed record PartitionIncrease(string Topic, int From, int To);

public sealed record KafkaTopicSettings(int Partitions, ILogger? Logger = null)
{
    public const string EnvironmentVariable = "KAFKA_TOPIC_PARTITIONS";

    public const int DefaultPartitions = 6;

    public static KafkaTopicSettings FromEnvironment(ILogger? logger = null) => new(Resolve(Environment.GetEnvironmentVariable(EnvironmentVariable)), logger);

    public static int Resolve(string? configured) =>
        int.TryParse(configured, out var parsed) && parsed >= 1 ? parsed : DefaultPartitions;
}

public static class KafkaTopics
{
    private const int AdminAttempts = 6;

    /// <summary>
    /// Creates the topics if they are missing. A consumer that subscribes to a topic nobody created yet would stall.
    /// </summary>
    public static Task<IReadOnlyList<PartitionIncrease>> EnsureAsync(string bootstrapServers, params string[] topics) =>
        EnsureAsync(bootstrapServers, KafkaTopicSettings.FromEnvironment(), topics);

    public static Task<IReadOnlyList<PartitionIncrease>> EnsureAsync(string bootstrapServers, KafkaTopicSettings settings, params string[] topics)
    {
        var wanted = settings.Partitions >= 1 ? settings.Partitions : KafkaTopicSettings.DefaultPartitions;
        return WithAdminAsync<IReadOnlyList<PartitionIncrease>>(bootstrapServers, async admin =>
        {
            var existing = new List<string>();
            try
            {
                await admin.CreateTopicsAsync(topics.Select(t => new TopicSpecification { Name = t, NumPartitions = wanted, ReplicationFactor = 1 }));
            }
            catch (CreateTopicsException ex) when (ex.Results.Where(r => r.Error.IsError).All(r => r.Error.Code == ErrorCode.TopicAlreadyExists))
            {
                existing.AddRange(ex.Results.Where(r => r.Error.IsError).Select(r => r.Topic));
            }

            return await RaiseAsync(admin, existing, wanted, settings.Logger);
        });
    }

    private static async Task<IReadOnlyList<PartitionIncrease>> RaiseAsync(IAdminClient admin, IReadOnlyList<string> existing, int wanted, ILogger? logger)
    {
        var raised = new List<PartitionIncrease>();
        foreach (var topic in existing)
        {
            var current = await PartitionCountAsync(admin, topic);
            if (current >= wanted)
            {
                continue;
            }

            try
            {
                await admin.CreatePartitionsAsync([new PartitionsSpecification { Topic = topic, IncreaseTo = wanted }]);
            }
            catch (CreatePartitionsException ex) when (ex.Results.All(r => r.Error.Code is ErrorCode.InvalidPartitions or ErrorCode.NoError))
            {
                continue;
            }

            raised.Add(new PartitionIncrease(topic, current, wanted));
            logger?.LogWarning(
                "Topic {Topic} raised from {From} to {To} partitions. Keys now hash differently for new records; older records stay where they are.",
                topic, current, wanted);
        }

        return raised;
    }

    /// <summary>
    /// A topic that CreateTopics just reported as existing can still answer a metadata request with no partitions until the
    /// broker's metadata cache catches up. Zero is never a real count for an existing topic, so the read waits for a positive one.
    /// </summary>
    public static Task<int> PartitionCountAsync(IAdminClient admin, string topic) =>
        KafkaMetadataConvergence.UntilAsync(
            () => PartitionsReported(admin.GetMetadata(topic, TimeSpan.FromSeconds(10)), topic),
            count => count > 0,
            $"partitions of topic {topic}");

    public static Task<int> PartitionCountAsync(string bootstrapServers, string topic, int? expected = null) =>
        WithAdminAsync(bootstrapServers, admin => KafkaMetadataConvergence.UntilAsync(
            () => PartitionsReported(admin.GetMetadata(topic, TimeSpan.FromSeconds(10)), topic),
            count => expected is { } wanted ? count == wanted : count > 0,
            $"partitions of topic {topic}{(expected is { } n ? $" to reach {n}" : string.Empty)}"));

    public static int PartitionsReported(Metadata metadata, string topic) =>
        metadata.Topics.FirstOrDefault(t => t.Topic == topic) is { Error.IsError: false } found ? found.Partitions.Count : 0;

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
    private static async Task WithAdminAsync(string bootstrapServers, Func<IAdminClient, Task> action) =>
        await WithAdminAsync<object?>(bootstrapServers, async admin =>
        {
            await action(admin);
            return null;
        });

    private static async Task<T> WithAdminAsync<T>(string bootstrapServers, Func<IAdminClient, Task<T>> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build();
                return await action(admin);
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
