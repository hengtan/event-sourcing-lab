using Lab.TestSupport;
using Npgsql;

namespace Lab.Ledger.IntegrationTests.Isolation;

/// <summary>
/// A throwaway schema in the lab's Postgres, so the races in this folder never touch the tables other tests use. Every connection from
/// <see cref="Data"/> resolves unqualified names inside the schema, and the schema is dropped when the test class is done.
/// </summary>
public sealed class IsolatedSchema : IAsyncDisposable
{
    public const string Connection = "Host=localhost;Username=lab;Password=lab;Database=ledger;Maximum Pool Size=20";

    private readonly NpgsqlDataSource _admin;

    private IsolatedSchema(NpgsqlDataSource admin, string name, NpgsqlDataSource data)
    {
        _admin = admin;
        Name = name;
        Data = data;
    }

    public string Name { get; }

    public NpgsqlDataSource Data { get; }

    public static bool Available => RequiresInfraFactAttribute.IsReachable(5432);

    public static async Task<IsolatedSchema> CreateAsync(string prefix)
    {
        var name = $"{prefix}_{Guid.NewGuid():N}"[..Math.Min(prefix.Length + 13, 60)];
        var admin = NpgsqlDataSource.Create(Connection);
        await using (var create = admin.CreateCommand($"CREATE SCHEMA {name}"))
        {
            await create.ExecuteNonQueryAsync();
        }

        var data = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(Connection) { SearchPath = name }.ConnectionString);
        return new IsolatedSchema(admin, name, data);
    }

    public NpgsqlDataSource Unpooled() =>
        NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(Connection) { SearchPath = Name, Pooling = false }.ConnectionString);

    public async Task ExecuteAsync(string sql)
    {
        await using var command = Data.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = Data.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync()
    {
        await Data.DisposeAsync();
        await using (var drop = _admin.CreateCommand($"DROP SCHEMA IF EXISTS {Name} CASCADE"))
        {
            await drop.ExecuteNonQueryAsync();
        }

        await _admin.DisposeAsync();
    }
}
