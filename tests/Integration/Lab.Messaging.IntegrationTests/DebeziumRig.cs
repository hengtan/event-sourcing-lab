using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Lab.Messaging.IntegrationTests;

/// <summary>
/// Postgres with logical decoding, a single node Kafka and Kafka Connect with the Debezium Postgres connector, all on one private Docker
/// network. Nothing binds a fixed port except the Kafka listener the test reads from, which takes a port that was free a moment before.
/// The connector is registered from the committed <c>infra/debezium/outbox-connector.json</c>, so the test checks the file the lab ships.
/// </summary>
public sealed class DebeziumRig : IAsyncLifetime
{
    public const string PostgresImage = "postgres:16";
    public const string KafkaImage = "apache/kafka:3.8.0";
    public const string ConnectImage = "quay.io/debezium/connect:2.7.3.Final";
    public const string ConnectorName = "outbox-connector";

    /// <summary>The topics Debezium creates get more than one partition, so landing on a single partition is decided by the key.</summary>
    public const int PartitionsPerTopic = 3;

    private static readonly Lazy<string?> Missing = new(FindMissing);

    private INetwork? _network;
    private PostgreSqlContainer? _postgres;
    private IContainer? _kafka;
    private IContainer? _connect;

    /// <summary>Why the rig cannot run on this machine, or null when Docker answers and every image is already pulled.</summary>
    public static string? Unavailable => Missing.Value;

    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public string KafkaBootstrap { get; private set; } = string.Empty;

    public Uri ConnectUri => new($"http://{_connect!.Hostname}:{_connect.GetMappedPublicPort(8083)}");

    public async Task InitializeAsync()
    {
        if (Unavailable is not null)
        {
            return;
        }

        _network = new NetworkBuilder().WithName("lab-cdc-" + Guid.NewGuid().ToString("N")[..8]).Build();
        await _network.CreateAsync();

        _postgres = new PostgreSqlBuilder(PostgresImage)
            .WithNetwork(_network).WithNetworkAliases("postgres")
            .WithUsername("lab").WithPassword("lab").WithDatabase("ledger")
            .WithCommand("-c", "wal_level=logical")
            .Build();

        var kafkaPort = FreePort();
        _kafka = new ContainerBuilder(KafkaImage)
            .WithNetwork(_network).WithNetworkAliases("kafka")
            .WithPortBinding(kafkaPort, 9092)
            .WithEnvironment("KAFKA_NODE_ID", "1")
            .WithEnvironment("KAFKA_PROCESS_ROLES", "broker,controller")
            .WithEnvironment("KAFKA_LISTENERS", "PLAINTEXT://:9092,CONTROLLER://:9093,INTERNAL://:29092")
            .WithEnvironment("KAFKA_ADVERTISED_LISTENERS", $"PLAINTEXT://localhost:{kafkaPort},INTERNAL://kafka:29092")
            .WithEnvironment("KAFKA_LISTENER_SECURITY_PROTOCOL_MAP", "CONTROLLER:PLAINTEXT,PLAINTEXT:PLAINTEXT,INTERNAL:PLAINTEXT")
            .WithEnvironment("KAFKA_CONTROLLER_LISTENER_NAMES", "CONTROLLER")
            .WithEnvironment("KAFKA_CONTROLLER_QUORUM_VOTERS", "1@kafka:9093")
            .WithEnvironment("KAFKA_INTER_BROKER_LISTENER_NAME", "INTERNAL")
            .WithEnvironment("KAFKA_OFFSETS_TOPIC_REPLICATION_FACTOR", "1")
            .WithEnvironment("KAFKA_NUM_PARTITIONS", PartitionsPerTopic.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .WithEnvironment("KAFKA_TRANSACTION_STATE_LOG_REPLICATION_FACTOR", "1")
            .WithEnvironment("KAFKA_TRANSACTION_STATE_LOG_MIN_ISR", "1")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Kafka Server started"))
            .Build();

        await Task.WhenAll(_postgres.StartAsync(), _kafka.StartAsync());
        KafkaBootstrap = $"localhost:{kafkaPort}";
        DataSource = NpgsqlDataSource.Create(_postgres.GetConnectionString());

        _connect = new ContainerBuilder(ConnectImage)
            .WithNetwork(_network).WithNetworkAliases("connect")
            .WithPortBinding(8083, true)
            .WithEnvironment("BOOTSTRAP_SERVERS", "kafka:29092")
            .WithEnvironment("GROUP_ID", "lab-connect")
            .WithEnvironment("CONFIG_STORAGE_TOPIC", "connect_configs")
            .WithEnvironment("OFFSET_STORAGE_TOPIC", "connect_offsets")
            .WithEnvironment("STATUS_STORAGE_TOPIC", "connect_statuses")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8083).ForPath("/connectors")))
            .Build();
        await _connect.StartAsync();
    }

    public Task StopConnectAsync() => _connect!.StopAsync();

    /// <summary>Starts Kafka Connect again after a stop. The mapped port can change, so read <see cref="ConnectUri"/> afterwards.</summary>
    public Task StartConnectAsync() => _connect!.StartAsync();

    public async Task DisposeAsync()
    {
        if (DataSource is not null)
        {
            await DataSource.DisposeAsync();
        }

        foreach (var container in new IAsyncDisposable?[] { _connect, _kafka, _postgres })
        {
            if (container is not null)
            {
                await container.DisposeAsync();
            }
        }

        if (_network is not null)
        {
            await _network.DeleteAsync();
            await _network.DisposeAsync();
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string? FindMissing()
    {
        if (Docker("info", "--format", "{{.ServerVersion}}") is not 0)
        {
            return "Docker is not reachable, so the Debezium CDC rig cannot start.";
        }

        var absent = new[] { PostgresImage, KafkaImage, ConnectImage }.Where(image => Docker("image", "inspect", image) is not 0).ToList();
        return absent.Count == 0
            ? null
            : $"Docker image(s) not available locally: {string.Join(", ", absent)}. Pull them first, for example `docker pull {absent[0]}`.";
    }

    private static int Docker(params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start)!;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            return process.WaitForExit(TimeSpan.FromSeconds(20)) ? process.ExitCode : -1;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return -1;
        }
    }

    internal static string Utf8(byte[]? bytes) => bytes is null ? string.Empty : Encoding.UTF8.GetString(bytes);
}

/// <summary>Skipped, with the reason in the test output, unless Docker answers and the three CDC images are already on this machine.</summary>
public sealed class RequiresDebeziumFactAttribute : FactAttribute
{
    public RequiresDebeziumFactAttribute()
    {
        if (DebeziumRig.Unavailable is { } reason)
        {
            Skip = reason;
        }
    }
}
