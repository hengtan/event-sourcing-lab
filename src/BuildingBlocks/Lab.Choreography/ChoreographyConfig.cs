using Microsoft.Extensions.Configuration;

namespace Lab.Choreography;

public static class ChoreographyConfig
{
    /// <summary>One convention for every service: Postgres:ConnectionString, Postgres:Database, Kafka:BootstrapServers, Kafka:TopicPrefix.</summary>
    public static ChoreographyOptions Read(
        IConfiguration configuration, string service, string publishTopic, IReadOnlyList<string> subscribeTopics, string schemaDdl) =>
        new(
            service,
            configuration["Postgres:ConnectionString"] ?? "Host=localhost;Port=5432;Username=lab;Password=lab;Database=ledger",
            configuration["Postgres:Database"] ?? service,
            configuration["Kafka:BootstrapServers"] ?? "localhost:9092",
            configuration["Kafka:TopicPrefix"] ?? string.Empty,
            publishTopic,
            subscribeTopics,
            schemaDdl);
}
