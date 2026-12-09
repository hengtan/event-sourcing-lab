using Lab.Messaging;
using Npgsql;

namespace Lab.Postgres;

public sealed class PostgresInbox(NpgsqlDataSource dataSource, IPostgresUnitOfWork unitOfWork) : IInbox
{
    private const string Insert = "INSERT INTO inbox (message_id, consumer) VALUES (@id, @consumer) ON CONFLICT DO NOTHING";

    public async Task<bool> TryRegisterAsync(Guid messageId, string consumer, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(Insert);
        command.Parameters.AddWithValue("id", messageId);
        command.Parameters.AddWithValue("consumer", consumer);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task ForgetAsync(Guid messageId, string consumer, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("DELETE FROM inbox WHERE message_id = @id AND consumer = @consumer");
        command.Parameters.AddWithValue("id", messageId);
        command.Parameters.AddWithValue("consumer", consumer);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// The safe consumer for Postgres. The inbox row and the business effect commit together, so a crash can neither
    /// lose the effect (registered but not applied) nor apply it twice. Returns false for a duplicate.
    /// </summary>
    public Task<bool> ProcessOnceAsync(
        Guid messageId, string consumer, Func<NpgsqlTransaction, CancellationToken, Task> effect, CancellationToken ct) =>
        unitOfWork.ExecuteAsync(async (transaction, token) =>
        {
            await using var command = new NpgsqlCommand(Insert, transaction.Connection, transaction);
            command.Parameters.AddWithValue("id", messageId);
            command.Parameters.AddWithValue("consumer", consumer);
            if (await command.ExecuteNonQueryAsync(token) == 0)
            {
                return false;
            }

            await effect(transaction, token);
            return true;
        }, ct);
}
