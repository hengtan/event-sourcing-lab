namespace Lab.TestSupport;

/// <summary>
/// For tests that kill the shared Kafka container or freeze a process. They run only when LAB_BROKER_CHAOS=1, on Kafka, with Postgres and
/// Kafka up, so a developer running the whole suite never has the broker stopped under the other tests.
/// </summary>
public sealed class RequiresBrokerChaosFactAttribute : FactAttribute
{
    public const string Variable = "LAB_BROKER_CHAOS";

    public const string ContainerVariable = "LAB_CHAOS_KAFKA_CONTAINER";

    public const string DefaultContainer = "event-sourcing-lab-kafka-1";

    public RequiresBrokerChaosFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(Variable) != "1")
        {
            Skip = $"Broker chaos is opt in: set {Variable}=1 to let this test stop the Kafka container ({KafkaContainer}).";
            return;
        }

        if (LabBroker.IsServiceBus)
        {
            Skip = "Broker chaos stops the Kafka container; the broker under test is the simulated Service Bus.";
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            Skip = "Broker chaos freezes a process with SIGSTOP, which Windows does not have.";
            return;
        }

        foreach (var port in new[] { 5432, 9092 })
        {
            if (!RequiresInfraFactAttribute.IsReachable(port))
            {
                Skip = $"Infrastructure not running: localhost:{port} refused the connection.";
                return;
            }
        }
    }

    public static string KafkaContainer => Environment.GetEnvironmentVariable(ContainerVariable) is { Length: > 0 } name ? name : DefaultContainer;
}
