using Lab.Kafka;
using Shouldly;
using Xunit;

namespace Lab.Messaging.IntegrationTests;

public class KafkaTopicSettingsTests
{
    [Fact]
    public void The_partition_count_comes_from_the_setting_and_falls_back_to_six_when_it_is_missing_or_invalid()
    {
        KafkaTopicSettings.Resolve("12").ShouldBe(12);
        KafkaTopicSettings.Resolve(null).ShouldBe(6);
        KafkaTopicSettings.Resolve("0").ShouldBe(6);
        KafkaTopicSettings.Resolve("many").ShouldBe(6);
    }
}
