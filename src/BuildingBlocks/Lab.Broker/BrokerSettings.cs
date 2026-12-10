using Microsoft.Extensions.Configuration;

namespace Lab.Broker;

public static class BrokerProviders
{
    public const string Kafka = "Kafka";
    public const string ServiceBusSimulated = "ServiceBusSimulated";
}

/// <summary>
/// Which broker a service talks to, read from configuration only. Choosing the broker is a deployment decision, never a code change:
/// <c>Broker:Provider</c> is Kafka or ServiceBusSimulated, and each provider has its own address.
/// </summary>
public sealed record BrokerSettings(string Provider, string KafkaBootstrap, string ServiceBusUrl, int? KafkaPartitions = null)
{
    /// <summary>Lets a test reach the simulator through an in-memory handler instead of a socket. Never read from configuration.</summary>
    public HttpMessageHandler? ServiceBusHandler { get; init; }

    public static BrokerSettings From(IConfiguration configuration) =>
        new(
            configuration["Broker:Provider"] ?? BrokerProviders.Kafka,
            configuration["Broker:Kafka:BootstrapServers"] ?? configuration["Kafka:BootstrapServers"] ?? "localhost:9092",
            configuration["Broker:ServiceBus:BaseUrl"] ?? "http://localhost:5091",
            int.TryParse(configuration["Broker:Kafka:Partitions"] ?? configuration[Lab.Kafka.KafkaTopicSettings.EnvironmentVariable], out var partitions) ? partitions : null);
}
