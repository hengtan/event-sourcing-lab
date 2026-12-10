using Microsoft.Extensions.Configuration;

namespace Lab.Choreography;

public static class ChoreographyConfig
{
    /// <summary>One convention for every service: Postgres:ConnectionString, Postgres:Database, Kafka:TopicPrefix and the Broker:* settings (see BrokerSettings).</summary>
    public static ChoreographyOptions Read(
        IConfiguration configuration, string service, string publishTopic, IReadOnlyList<string> subscribeTopics, string schemaDdl) =>
        new(
            service,
            configuration["Postgres:ConnectionString"] ?? "Host=localhost;Port=5432;Username=lab;Password=lab;Database=ledger",
            configuration["Postgres:Database"] ?? service,
            Lab.Broker.BrokerSettings.From(configuration),
            configuration["Kafka:TopicPrefix"] ?? string.Empty,
            publishTopic,
            subscribeTopics,
            schemaDdl);
}

public static class PrivacyConfig
{
    /// <summary>Privacy:ConnectionString and Privacy:Database are optional. Privacy:MasterKey has no default on purpose.</summary>
    public static Lab.Postgres.PersonalDataOptions Read(IConfiguration configuration) =>
        new(
            configuration["Privacy:ConnectionString"] ?? configuration["Postgres:ConnectionString"] ?? "Host=localhost;Port=5432;Username=lab;Password=lab;Database=ledger",
            configuration["Privacy:Database"] ?? "privacy",
            configuration["Privacy:MasterKey"] ?? string.Empty);
}
