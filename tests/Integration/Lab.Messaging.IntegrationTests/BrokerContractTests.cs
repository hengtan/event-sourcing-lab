using Lab.TestSupport;

namespace Lab.Messaging.IntegrationTests;

/// <summary>The simulated Service Bus, in the same process. Always runs.</summary>
public class BrokerContractInProcessTests
{
    private static async Task Run(Func<IBrokerRig, Task> contract)
    {
        await using var rig = new FakeInProcessRig();
        await contract(rig);
    }

    [Fact]
    public Task Delivery_keeps_id_type_key_payload_and_correlation() => Run(BrokerContract.Delivery_keeps_id_type_key_payload_and_correlation);

    [Fact]
    public Task A_failing_handler_is_retried_until_it_succeeds() => Run(BrokerContract.A_failing_handler_is_retried_until_it_succeeds);

    [Fact]
    public Task A_poison_message_ends_in_the_dead_letter_destination() => Run(BrokerContract.A_poison_message_ends_in_the_dead_letter_destination_after_max_attempts);

    [Fact]
    public Task Every_group_gets_its_own_copy() => Run(BrokerContract.Every_group_gets_its_own_copy);

    [Fact]
    public Task Messages_with_the_same_key_arrive_in_order() => Run(BrokerContract.Messages_with_the_same_key_arrive_in_order);

    [Fact]
    public Task The_trace_of_the_publisher_continues_in_the_consumer() => Run(BrokerContract.The_trace_of_the_publisher_continues_in_the_consumer);

    [Fact]
    public Task Scheduled_delivery_is_honoured_or_refused_as_declared() => Run(BrokerContract.Scheduled_delivery_is_honoured_or_refused_as_declared);

    [Fact]
    public Task Duplicate_message_ids_are_dropped_or_delivered_as_declared() => Run(BrokerContract.Duplicate_message_ids_are_dropped_or_delivered_as_declared);
}

/// <summary>The simulated Service Bus as its own HTTP service, the way the container runs.</summary>
public class BrokerContractOverHttpTests
{
    private static async Task Run(Func<IBrokerRig, Task> contract)
    {
        await using var rig = new FakeOverHttpRig();
        await contract(rig);
    }

    [Fact]
    public Task Delivery_keeps_id_type_key_payload_and_correlation() => Run(BrokerContract.Delivery_keeps_id_type_key_payload_and_correlation);

    [Fact]
    public Task A_failing_handler_is_retried_until_it_succeeds() => Run(BrokerContract.A_failing_handler_is_retried_until_it_succeeds);

    [Fact]
    public Task A_poison_message_ends_in_the_dead_letter_destination() => Run(BrokerContract.A_poison_message_ends_in_the_dead_letter_destination_after_max_attempts);

    [Fact]
    public Task Every_group_gets_its_own_copy() => Run(BrokerContract.Every_group_gets_its_own_copy);

    [Fact]
    public Task Messages_with_the_same_key_arrive_in_order() => Run(BrokerContract.Messages_with_the_same_key_arrive_in_order);

    [Fact]
    public Task The_trace_of_the_publisher_continues_in_the_consumer() => Run(BrokerContract.The_trace_of_the_publisher_continues_in_the_consumer);

    [Fact]
    public Task Scheduled_delivery_is_honoured_or_refused_as_declared() => Run(BrokerContract.Scheduled_delivery_is_honoured_or_refused_as_declared);

    [Fact]
    public Task Duplicate_message_ids_are_dropped_or_delivered_as_declared() => Run(BrokerContract.Duplicate_message_ids_are_dropped_or_delivered_as_declared);
}

/// <summary>The real Kafka, so the same contract proves the two brokers are interchangeable. Skipped unless `make up` is running.</summary>
public class BrokerContractKafkaTests
{
    private static async Task Run(Func<IBrokerRig, Task> contract)
    {
        await using var rig = new KafkaRig();
        await contract(rig);
    }

    [RequiresInfraFact(9092)]
    public Task Delivery_keeps_id_type_key_payload_and_correlation() => Run(BrokerContract.Delivery_keeps_id_type_key_payload_and_correlation);

    [RequiresInfraFact(9092)]
    public Task A_failing_handler_is_retried_until_it_succeeds() => Run(BrokerContract.A_failing_handler_is_retried_until_it_succeeds);

    [RequiresInfraFact(9092)]
    public Task A_poison_message_ends_in_the_dead_letter_destination() => Run(BrokerContract.A_poison_message_ends_in_the_dead_letter_destination_after_max_attempts);

    [RequiresInfraFact(9092)]
    public Task Every_group_gets_its_own_copy() => Run(BrokerContract.Every_group_gets_its_own_copy);

    [RequiresInfraFact(9092)]
    public Task Messages_with_the_same_key_arrive_in_order() => Run(BrokerContract.Messages_with_the_same_key_arrive_in_order);

    [RequiresInfraFact(9092)]
    public Task The_trace_of_the_publisher_continues_in_the_consumer() => Run(BrokerContract.The_trace_of_the_publisher_continues_in_the_consumer);

    [RequiresInfraFact(9092)]
    public Task Scheduled_delivery_is_honoured_or_refused_as_declared() => Run(BrokerContract.Scheduled_delivery_is_honoured_or_refused_as_declared);

    [RequiresInfraFact(9092)]
    public Task Duplicate_message_ids_are_dropped_or_delivered_as_declared() => Run(BrokerContract.Duplicate_message_ids_are_dropped_or_delivered_as_declared);
}
