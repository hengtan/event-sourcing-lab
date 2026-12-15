using System.Net.Sockets;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Lab.Ledger.Application;
using Lab.Ledger.Infrastructure;
using Npgsql;

namespace Lab.Ledger.IntegrationTests;

/// <summary>Skipped unless a Docker daemon answers on its unix socket, because the replica tests start their own containers.</summary>
public sealed class RequiresDockerFactAttribute : FactAttribute
{
    public RequiresDockerFactAttribute()
    {
        if (!PostgresReplicaFixture.DockerAvailable())
        {
            Skip = "Docker is not running: the primary and replica containers cannot start.";
        }
    }
}

/// <summary>
/// A Postgres 16 primary and a streaming replica built from it with pg_basebackup, on their own Docker network and random host ports,
/// so the tests never clash with the stack from `make up` or with other runs.
/// </summary>
public sealed class PostgresReplicaFixture : IAsyncLifetime
{
    private const string Image = "postgres:16";
    private const string User = "lab";
    private const string Password = "lab";
    private const string Database = "ledger";

    private const string AllowReplication = """
        #!/bin/bash
        echo "host replication all all scram-sha-256" >> "$PGDATA/pg_hba.conf"
        """;

    private const string StartReplica = """
        set -e
        export PGPASSWORD=lab
        until pg_basebackup -h primary -U lab -D "$PGDATA" -R -X stream -c fast; do rm -rf "$PGDATA"/*; sleep 1; done
        chown -R postgres:postgres "$PGDATA"
        chmod 700 "$PGDATA"
        exec gosu postgres postgres -c hot_standby=on
        """;

    private INetwork? _network;
    private IContainer? _primary;
    private IContainer? _replica;

    public NpgsqlDataSource Primary { get; private set; } = null!;

    public NpgsqlDataSource Replica { get; private set; } = null!;

    public string PrimaryConnection { get; private set; } = string.Empty;

    public string ReplicaConnection { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        if (!DockerAvailable())
        {
            return;
        }

        _network = new NetworkBuilder().WithName("lab-replica-" + Guid.NewGuid().ToString("N")[..8]).Build();
        await _network.CreateAsync();

        _primary = new ContainerBuilder(Image)
            .WithNetwork(_network)
            .WithNetworkAliases("primary")
            .WithEnvironment("POSTGRES_USER", User)
            .WithEnvironment("POSTGRES_PASSWORD", Password)
            .WithEnvironment("POSTGRES_DB", Database)
            .WithResourceMapping(Encoding.UTF8.GetBytes(AllowReplication), FilePath.Of("/docker-entrypoint-initdb.d/10-replication.sh"))
            .WithCommand("-c", "wal_level=replica", "-c", "max_wal_senders=5")
            .WithPortBinding(5432, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("pg_isready", "-h", "127.0.0.1", "-U", User, "-d", Database))
            .Build();
        await _primary.StartAsync();

        _replica = new ContainerBuilder(Image)
            .WithNetwork(_network)
            .WithEntrypoint("bash", "-c", StartReplica)
            .WithPortBinding(5432, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("pg_isready", "-h", "127.0.0.1", "-U", User, "-d", Database))
            .Build();
        await _replica.StartAsync();

        PrimaryConnection = Connection(_primary);
        ReplicaConnection = Connection(_replica);
        Primary = NpgsqlDataSource.Create(PrimaryConnection);
        Replica = NpgsqlDataSource.Create(ReplicaConnection);
        await PostgresJournalStore.EnsureAsync(Primary, default);
        await PostgresOpsStore.EnsureAsync(Primary, default);
        await PostgresFundHoldSchedule.EnsureAsync(Primary, default);
        await WaitForReplicaAsync(TimeSpan.FromSeconds(30));
    }

    public async Task DisposeAsync()
    {
        if (Primary is not null)
        {
            await Primary.DisposeAsync();
        }

        if (Replica is not null)
        {
            await Replica.DisposeAsync();
        }

        foreach (var container in new[] { _replica, _primary })
        {
            if (container is not null)
            {
                await container.DisposeAsync();
            }
        }

        if (_network is not null)
        {
            await _network.DisposeAsync();
        }
    }

    public IWalPositions Positions() => new PostgresWalPositions(Primary, new ReplicaDataSource(Replica), TimeProvider.System);

    public async Task PauseReplayAsync()
    {
        await Exec(Replica, "SELECT pg_wal_replay_pause()");
        for (var i = 0; i < 200; i++)
        {
            await using var state = Replica.CreateCommand("SELECT pg_get_wal_replay_pause_state()");
            if ((string?)await state.ExecuteScalarAsync() == "paused")
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("The replica did not pause replay.");
    }

    public Task ResumeReplayAsync() => Exec(Replica, "SELECT pg_wal_replay_resume()");

    /// <summary>Freezes the replica's processes, so it neither answers nor refuses: the case a dropped network or a stuck host produces.</summary>
    public Task FreezeReplicaAsync() => _replica!.PauseAsync();

    public Task ThawReplicaAsync() => _replica!.UnpauseAsync();

    /// <summary>Waits until the replica replayed everything the primary had written when the call started.</summary>
    public async Task WaitForReplicaAsync(TimeSpan bound)
    {
        var positions = Positions();
        var target = await positions.PrimaryAsync(default);
        var deadline = DateTime.UtcNow + bound;
        while (DateTime.UtcNow < deadline)
        {
            if (await positions.ReplayedAsync(default) is { } replayed && replayed >= target)
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException($"The replica did not reach {target} within {bound}.");
    }

    public static bool DockerAvailable()
    {
        var host = Environment.GetEnvironmentVariable("DOCKER_HOST");
        var candidates = new List<string>();
        if (host is not null && host.StartsWith("unix://", StringComparison.Ordinal))
        {
            candidates.Add(host["unix://".Length..]);
        }

        candidates.Add("/var/run/docker.sock");
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker", "run", "docker.sock"));
        foreach (var path in candidates.Where(File.Exists))
        {
            try
            {
                using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                socket.Connect(new UnixDomainSocketEndPoint(path));
                return true;
            }
            catch (SocketException)
            {
            }
        }

        return false;
    }

    private static string Connection(IContainer container) =>
        $"Host={container.Hostname};Port={container.GetMappedPublicPort(5432)};Username={User};Password={Password};Database={Database};Pooling=true";

    private static async Task Exec(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
