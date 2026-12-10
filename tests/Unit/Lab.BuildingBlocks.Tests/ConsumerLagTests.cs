using Lab.Kafka;
using Lab.SharedKernel;
using Lab.TestSupport;

namespace Lab.BuildingBlocks.Tests;

public sealed class ConsumerLagTests
{
    private static PartitionLag Partition(string group, string topic, int partition, long? committed, long low, long high) =>
        new(group, topic, partition, committed, low, high);

    [Theory]
    [InlineData(10L, 0L, 10L, 0L)]
    [InlineData(4L, 0L, 10L, 6L)]
    [InlineData(0L, 0L, 10L, 10L)]
    [InlineData(null, 0L, 10L, 10L)]
    [InlineData(null, 5L, 12L, 7L)]
    [InlineData(3L, 5L, 12L, 7L)]
    [InlineData(20L, 0L, 10L, 0L)]
    [InlineData(-1001L, 0L, 10L, 10L)]
    [InlineData(null, 0L, 0L, 0L)]
    public void Lag_is_the_high_watermark_minus_the_next_offset_to_read_and_never_negative(long? committed, long low, long high, long expected)
    {
        ConsumerLag.For(committed, low, high).ShouldBe(expected);
    }

    [Fact]
    public void A_topic_lag_is_the_sum_over_its_partitions_and_topics_stay_apart()
    {
        PartitionLag[] partitions =
        [
            Partition("g", "orders", 0, 5, 0, 8),
            Partition("g", "orders", 1, null, 0, 4),
            Partition("g", "orders", 2, 9, 0, 9),
            Partition("g", "payments", 0, 1, 0, 2),
        ];

        var byTopic = ConsumerLag.SumByTopic(partitions);

        byTopic["orders"].ShouldBe(7);
        byTopic["payments"].ShouldBe(1);
        byTopic.Count.ShouldBe(2);
    }

    [Fact]
    public void The_gauge_reports_one_value_per_group_and_topic_and_follows_the_latest_sample()
    {
        using var metrics = new MetricRecorder();
        var group = "g-" + Guid.NewGuid().ToString("N")[..8];

        KafkaLagMonitor.Publish(group, [Partition(group, "orders", 0, 0, 0, 3), Partition(group, "orders", 1, 0, 0, 4), Partition(group, "payments", 0, 0, 0, 1)]);
        metrics.Gauge("lab.kafka.consumer_lag");
        KafkaLagMonitor.Publish(group, [Partition(group, "orders", 0, 3, 0, 3), Partition(group, "orders", 1, 4, 0, 4)]);
        metrics.Gauge("lab.kafka.consumer_lag");

        var mine = metrics.Of("lab.kafka.consumer_lag", "group", group);
        mine.Where(s => (string?)s.Tags["topic"] == "orders").Select(s => s.Value).ShouldBe([7, 0]);
        mine.Where(s => (string?)s.Tags["topic"] == "payments").Select(s => s.Value).ShouldBe([1, 1]);
    }

    [Fact]
    public void A_group_that_stops_being_measured_leaves_no_stale_gauge()
    {
        using var metrics = new MetricRecorder();
        var gone = "g-" + Guid.NewGuid().ToString("N")[..8];
        var kept = "g-" + Guid.NewGuid().ToString("N")[..8];
        KafkaLagMonitor.Publish(gone, [Partition(gone, "orders", 0, 0, 0, 9)]);
        KafkaLagMonitor.Publish(kept, [Partition(kept, "orders", 0, 0, 0, 2)]);

        LabMetrics.ConsumerLagForgotten(gone);
        metrics.Gauge("lab.kafka.consumer_lag");

        metrics.Of("lab.kafka.consumer_lag", "group", gone).ShouldBeEmpty();
        metrics.Of("lab.kafka.consumer_lag", "group", kept).Single().Value.ShouldBe(2);
        LabMetrics.ConsumerLagForgotten(kept);
    }

    [Fact]
    public void The_sampling_interval_comes_from_the_environment_and_zero_turns_it_off()
    {
        var previous = Environment.GetEnvironmentVariable(KafkaLagMonitor.IntervalEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(KafkaLagMonitor.IntervalEnvironmentVariable, null);
            KafkaLagMonitor.IntervalFromEnvironment().ShouldBe(TimeSpan.FromSeconds(15));
            Environment.SetEnvironmentVariable(KafkaLagMonitor.IntervalEnvironmentVariable, "30");
            KafkaLagMonitor.IntervalFromEnvironment().ShouldBe(TimeSpan.FromSeconds(30));
            Environment.SetEnvironmentVariable(KafkaLagMonitor.IntervalEnvironmentVariable, "0");
            KafkaLagMonitor.IntervalFromEnvironment().ShouldBeNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable(KafkaLagMonitor.IntervalEnvironmentVariable, previous);
        }
    }
}
