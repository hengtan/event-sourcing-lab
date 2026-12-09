using Npgsql;

namespace Lab.Postgres;

/// <summary>
/// Gives repositories one place to get a command. Inside a unit of work it joins the transaction; outside it runs on its own.
/// Repositories written against this never know whether they are part of a larger atomic step.
/// </summary>
public sealed class PostgresSession(NpgsqlDataSource dataSource)
{
    public NpgsqlCommand Command(string sql, params (string Name, object? Value)[] parameters)
    {
        var transaction = PostgresTransactionContext.Current;
        var command = transaction is null ? dataSource.CreateCommand(sql) : new NpgsqlCommand(sql, transaction.Connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }
}
