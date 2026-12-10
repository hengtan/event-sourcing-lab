using System.Net.Sockets;

namespace Lab.TestSupport;

/// <summary>Skipped unless every given localhost port accepts connections (run `make up`).</summary>
public sealed class RequiresInfraFactAttribute : FactAttribute
{
    public const string EventStoreConnection = "esdb://localhost:2113?tls=false";
    public const string MongoConnection = "mongodb://localhost:27017/?directConnection=true";
    public const string PostgresHost = "localhost";
    public const string KafkaBootstrap = "localhost:9092";
    public const string RedisConnection = "localhost:6379";

    public RequiresInfraFactAttribute(params int[] ports)
    {
        foreach (var port in ports)
        {
            if (!IsOpen(port))
            {
                Skip = $"Infrastructure not running: localhost:{port} refused the connection (run `make up` / `make up-all`).";
                return;
            }
        }
    }

    public static bool IsReachable(int port) => IsOpen(port);

    private static bool IsOpen(int port)
    {
        try
        {
            using var tcp = new TcpClient();
            tcp.ConnectAsync("localhost", port).Wait(TimeSpan.FromMilliseconds(500));
            return tcp.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
