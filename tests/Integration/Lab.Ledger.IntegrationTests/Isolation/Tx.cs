using System.Data;
using Npgsql;

namespace Lab.Ledger.IntegrationTests.Isolation;

/// <summary>
/// One open transaction on its own connection, driven step by step by the test. Two of these side by side reproduce an interleaving
/// exactly, instead of hoping the scheduler produces it.
/// </summary>
public sealed class Tx : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;

    private Tx(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    public NpgsqlConnection Connection => _connection;

    public NpgsqlTransaction Transaction => _transaction;

    public static async Task<Tx> BeginAsync(NpgsqlDataSource data, IsolationLevel level = IsolationLevel.ReadCommitted)
    {
        var connection = await data.OpenConnectionAsync();
        var transaction = await connection.BeginTransactionAsync(level);
        return new Tx(connection, transaction);
    }

    public async Task<int> ExecuteAsync(string sql, params object[] parameters)
    {
        await using var command = Command(sql, parameters);
        return await command.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql, params object[] parameters)
    {
        await using var command = Command(sql, parameters);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    public Task CommitAsync() => _transaction.CommitAsync();

    public Task RollbackAsync() => _transaction.RollbackAsync();

    public async ValueTask DisposeAsync()
    {
        await _transaction.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private NpgsqlCommand Command(string sql, object[] parameters)
    {
        var command = new NpgsqlCommand(sql, _connection, _transaction);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        }

        return command;
    }
}
