using Confluent.Kafka;
using Lab.Kafka;

namespace Lab.BuildingBlocks.Tests;

public sealed class KafkaMetadataConvergenceTests
{
    [Fact]
    public async Task A_partition_count_of_zero_is_a_cache_that_has_not_caught_up_so_the_read_waits_for_the_real_count()
    {
        var answers = new Queue<int>([0, 0, 0, 1]);

        var count = await KafkaMetadataConvergence.UntilAsync(
            () => answers.Dequeue(), n => n > 0, "partitions of topic t", TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1));

        count.ShouldBe(1);
        answers.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_read_that_is_already_settled_answers_at_once_without_a_second_read()
    {
        var reads = 0;

        var count = await KafkaMetadataConvergence.UntilAsync(
            () => ++reads * 6, n => n > 0, "partitions of topic t", TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1));

        count.ShouldBe(6);
        reads.ShouldBe(1);
    }

    [Fact]
    public async Task A_topic_that_never_shows_up_fails_loudly_instead_of_reporting_zero_partitions()
    {
        var failure = await Should.ThrowAsync<TimeoutException>(() => KafkaMetadataConvergence.UntilAsync(
            () => 0, n => n > 0, "partitions of topic missing", TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5)));

        failure.Message.ShouldContain("partitions of topic missing");
        failure.Message.ShouldContain("Last value: 0");
    }

    private static Metadata Reply(params TopicMetadata[] topics) => new([], [.. topics], 0, "broker");

    private static PartitionMetadata Partition(int id) => new(id, 0, [0], [0], new Error(ErrorCode.NoError));

    [Fact]
    public void A_topic_the_broker_lists_without_partitions_reports_zero_so_the_caller_keeps_waiting()
    {
        var reply = Reply(new TopicMetadata("t", [], new Error(ErrorCode.NoError)));

        KafkaTopics.PartitionsReported(reply, "t").ShouldBe(0);
    }

    [Fact]
    public void A_topic_answered_with_an_error_or_missing_from_the_reply_reports_zero()
    {
        var failed = Reply(new TopicMetadata("t", [Partition(0)], new Error(ErrorCode.LeaderNotAvailable)));

        KafkaTopics.PartitionsReported(failed, "t").ShouldBe(0);
        KafkaTopics.PartitionsReported(Reply(), "t").ShouldBe(0);
    }

    [Fact]
    public void A_healthy_topic_reports_its_real_partition_count()
    {
        var reply = Reply(new TopicMetadata("t", [Partition(0), Partition(1), Partition(2)], new Error(ErrorCode.NoError)));

        KafkaTopics.PartitionsReported(reply, "t").ShouldBe(3);
    }
}
