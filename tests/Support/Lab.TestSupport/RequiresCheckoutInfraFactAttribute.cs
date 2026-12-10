namespace Lab.TestSupport;

/// <summary>
/// Which broker the checkout tests run against. Postgres is always needed. The broker is Kafka by default, or the simulated Service Bus
/// when LAB_BROKER=servicebus, and the test is skipped unless that broker is up. The test code itself is the same for both.
/// </summary>
public static class LabBroker
{
    public const int ServiceBusPort = 5091;

    public const string Kafka = "Kafka";

    public const string ServiceBusSimulated = "ServiceBusSimulated";

    public static bool IsServiceBus => string.Equals(Environment.GetEnvironmentVariable("LAB_BROKER"), "servicebus", StringComparison.OrdinalIgnoreCase);

    public static string ServiceBusUrl => $"http://localhost:{ServiceBusPort}";

    public static string Name => IsServiceBus ? ServiceBusSimulated : Kafka;
}

public sealed class RequiresCheckoutInfraFactAttribute : FactAttribute
{
    /// <param name="onlyBroker">For a test that asserts something only one broker has: Kafka keeps a replayable log, Service Bus does not.</param>
    public RequiresCheckoutInfraFactAttribute(string? onlyBroker = null)
    {
        if (onlyBroker is not null && onlyBroker != LabBroker.Name)
        {
            Skip = $"This test describes {onlyBroker} behaviour; the broker under test is {LabBroker.Name}.";
            return;
        }

        foreach (var port in new[] { 5432, LabBroker.IsServiceBus ? LabBroker.ServiceBusPort : 9092 })
        {
            if (!RequiresInfraFactAttribute.IsReachable(port))
            {
                Skip = $"Infrastructure not running: localhost:{port} refused the connection (broker under test: {LabBroker.Name}).";
                return;
            }
        }
    }
}
