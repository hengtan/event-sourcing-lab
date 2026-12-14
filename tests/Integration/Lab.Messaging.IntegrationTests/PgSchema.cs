using Lab.Postgres;
using Npgsql;

namespace Lab.Messaging.IntegrationTests;

/// <summary>One throwaway schema per test, so tests never see each other's rows.</summary>
internal sealed class PgSchema : IAsyncDisposable
{
    public const string Admin = "Host=localhost;Port=5432;Username=lab;Password=lab;Database=ledger";

    public const string BusinessDdl = """
        CREATE TABLE IF NOT EXISTS users (id uuid PRIMARY KEY, name text NOT NULL);
        CREATE TABLE IF NOT EXISTS effects (message_id uuid NOT NULL);
        """;

    private readonly string _name;

    private PgSchema(string name, string connectionString)
    {
        _name = name;
        ConnectionString = connectionString;
        DataSource = NpgsqlDataSource.Create(connectionString);
    }

    public NpgsqlDataSource DataSource { get; }

    /// <summary>Points at this schema, for a second process that has to share it.</summary>
    public string ConnectionString { get; }

    public static async Task<PgSchema> CreateAsync()
    {
        var name = "lab_test_" + Guid.NewGuid().ToString("N")[..12];
        await using (var admin = NpgsqlDataSource.Create(Admin))
        {
            await using var create = admin.CreateCommand($"CREATE SCHEMA {name}");
            await create.ExecuteNonQueryAsync();
        }

        var schema = new PgSchema(name, new NpgsqlConnectionStringBuilder(Admin) { SearchPath = name }.ConnectionString);
        await PostgresSchema.EnsureAsync(schema.DataSource, default, BusinessDdl);
        return schema;
    }

    public async Task<long> CountAsync(string table)
    {
        await using var command = DataSource.CreateCommand($"SELECT count(*) FROM {table}");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync()
    {
        await DataSource.DisposeAsync();
        await using var admin = NpgsqlDataSource.Create(Admin);
        await using var drop = admin.CreateCommand($"DROP SCHEMA {_name} CASCADE");
        await drop.ExecuteNonQueryAsync();
    }
}
