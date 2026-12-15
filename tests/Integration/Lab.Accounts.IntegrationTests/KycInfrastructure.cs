using System.Security.Cryptography;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Lab.Accounts.IntegrationTests;

/// <summary>Skipped when no Docker daemon answers, because the KYC tests start their own MinIO and Postgres with Testcontainers.</summary>
public sealed class RequiresDockerFactAttribute : FactAttribute
{
    public RequiresDockerFactAttribute()
    {
        if (!DockerAvailable())
        {
            Skip = "Docker is not running: the KYC tests start MinIO and Postgres with Testcontainers.";
        }
    }

    public static bool DockerAvailable() =>
        Environment.GetEnvironmentVariable("DOCKER_HOST") is { Length: > 0 }
        || File.Exists("/var/run/docker.sock")
        || File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker", "run", "docker.sock"));
}

public sealed class RequiresDockerTheoryAttribute : TheoryAttribute
{
    public RequiresDockerTheoryAttribute()
    {
        if (!RequiresDockerFactAttribute.DockerAvailable())
        {
            Skip = "Docker is not running: the KYC tests start MinIO and Postgres with Testcontainers.";
        }
    }
}

/// <summary>
/// One MinIO and one Postgres for the whole KYC collection. The Bitnami MinIO image starts a throwaway server for its setup, stops it and
/// starts the real one, so the container is ready only after the real one logs its API address. Both run on ports Docker picks, so they
/// never clash with a stack already running on this machine. The MinIO credentials are random for every run and never leave the test process.
/// </summary>
public sealed class KycInfrastructure : IAsyncLifetime
{
    public const string MinioImage = "bitnamilegacy/minio:2025.7.23-debian-12-r5";

    private IContainer? _minio;
    private PostgreSqlContainer? _postgres;

    public string AccessKey { get; } = "kyc" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

    public string SecretKey { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public string MinioEndpoint { get; private set; } = string.Empty;

    public string PostgresConnection { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        if (!RequiresDockerFactAttribute.DockerAvailable())
        {
            return;
        }

        _minio = new ContainerBuilder(MinioImage)
            .WithEnvironment("MINIO_ROOT_USER", AccessKey)
            .WithEnvironment("MINIO_ROOT_PASSWORD", SecretKey)
            .WithPortBinding(9000, true)
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilMessageIsLogged("API: ")
                .UntilHttpRequestIsSucceeded(r => r.ForPort(9000).ForPath("/minio/health/live")))
            .Build();
        _postgres = new PostgreSqlBuilder("postgres:16").Build();
        await Task.WhenAll(_minio.StartAsync(), _postgres.StartAsync());
        MinioEndpoint = $"http://127.0.0.1:{_minio.GetMappedPublicPort(9000)}";
        PostgresConnection = _postgres.GetConnectionString();
    }

    /// <summary>A fresh database, so the scan worker of one test never sees the rows of another.</summary>
    public async Task<string> NewDatabaseAsync()
    {
        var name = "kyc_" + Guid.NewGuid().ToString("N")[..12];
        await using (var connection = new NpgsqlConnection(PostgresConnection))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
            await create.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(PostgresConnection) { Database = name }.ConnectionString;
    }

    public async Task DisposeAsync()
    {
        if (_minio is not null)
        {
            await _minio.DisposeAsync();
        }

        if (_postgres is not null)
        {
            await _postgres.DisposeAsync();
        }
    }
}

[CollectionDefinition(Name)]
public sealed class KycInfrastructureGroup : ICollectionFixture<KycInfrastructure>
{
    public const string Name = "kyc";
}
