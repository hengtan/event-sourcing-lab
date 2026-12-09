using System.Net.Sockets;

namespace Lab.TestSupport;

/// <summary>Skipped unless EventStoreDB answers on localhost:2113 (run `make up`).</summary>
public sealed class RequiresEventStoreFactAttribute : FactAttribute
{
    public const string ConnectionString = "esdb://localhost:2113?tls=false";

    public RequiresEventStoreFactAttribute()
    {
        try
        {
            using var tcp = new TcpClient();
            tcp.ConnectAsync("localhost", 2113).Wait(TimeSpan.FromMilliseconds(500));
            if (!tcp.Connected)
            {
                Skip = "EventStoreDB is not running on localhost:2113 (run `make up`).";
            }
        }
        catch (Exception)
        {
            Skip = "EventStoreDB is not running on localhost:2113 (run `make up`).";
        }
    }
}
