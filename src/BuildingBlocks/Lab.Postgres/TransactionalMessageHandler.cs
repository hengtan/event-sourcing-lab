using Lab.Messaging;
using Npgsql;

namespace Lab.Postgres;

/// <summary>
/// The consumer every choreographed service uses: inbox row, business effect and the events it emits commit together or not at all.
/// A redelivery finds the inbox row and does nothing.
/// </summary>
public sealed class TransactionalMessageHandler(PostgresInbox inbox, EventDispatcher dispatcher, string consumer) : IMessageHandler
{
    public Task HandleAsync(ConsumedMessage message, CancellationToken ct) =>
        inbox.ProcessOnceAsync(message.MessageId, consumer, (_, token) => dispatcher.DispatchAsync(message, token), ct);
}

public static class PostgresDatabase
{
    /// <summary>Each service owns its database. Creating it on startup keeps the lab free of manual setup.</summary>
    public static async Task EnsureExistsAsync(string adminConnectionString, string database, CancellationToken ct)
    {
        await using var admin = NpgsqlDataSource.Create(adminConnectionString);
        await using var exists = admin.CreateCommand("SELECT 1 FROM pg_database WHERE datname = @name");
        exists.Parameters.AddWithValue("name", database);
        if (await exists.ExecuteScalarAsync(ct) is not null)
        {
            return;
        }

        try
        {
            await using var create = admin.CreateCommand($"CREATE DATABASE \"{database}\"");
            await create.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DuplicateDatabase or PostgresErrorCodes.UniqueViolation)
        {
        }
    }

    public static string WithDatabase(string connectionString, string database) =>
        new NpgsqlConnectionStringBuilder(connectionString) { Database = database }.ConnectionString;
}
