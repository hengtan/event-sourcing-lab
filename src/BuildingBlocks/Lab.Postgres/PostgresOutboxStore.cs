using Lab.Messaging;
using Npgsql;

namespace Lab.Postgres;

public sealed class PostgresOutboxStore(NpgsqlDataSource dataSource, TimeProvider clock) : IOutboxStore
{
    public async Task AddAsync(OutboxMessage message, CancellationToken ct)
    {
        var transaction = PostgresTransactionContext.Current
            ?? throw new InvalidOperationException(
                "The outbox must be written inside IPostgresUnitOfWork.ExecuteAsync. Writing it outside a transaction is a dual write.");

        await using var command = new NpgsqlCommand(
            "INSERT INTO outbox (id, type, payload, key, created_at, correlation_id, trace_parent) VALUES (@id, @type, @payload, @key, @at, @correlation, @trace)",
            transaction.Connection, transaction);
        command.Parameters.AddWithValue("id", message.Id);
        command.Parameters.AddWithValue("type", message.Type);
        command.Parameters.AddWithValue("payload", message.Payload);
        command.Parameters.AddWithValue("key", (object?)message.Key ?? DBNull.Value);
        command.Parameters.AddWithValue("at", message.CreatedAt);
        command.Parameters.AddWithValue("correlation", (object?)message.CorrelationId ?? DBNull.Value);
        command.Parameters.AddWithValue("trace", (object?)message.TraceParent ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<OutboxBacklog> GetBacklogAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT count(*), coalesce(extract(epoch FROM (now() - min(created_at))), 0)::float8 FROM outbox WHERE published_at IS NULL");
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new OutboxBacklog(reader.GetInt64(0), reader.GetDouble(1));
    }

    public async Task<IReadOnlyList<OutboxMessage>> FetchPendingAsync(int batchSize, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT id, type, payload, key, created_at, correlation_id, trace_parent FROM outbox WHERE published_at IS NULL ORDER BY created_at, id LIMIT @n");
        command.Parameters.AddWithValue("n", batchSize);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<OutboxMessage>();
        while (await reader.ReadAsync(ct))
        {
            rows.Add(new OutboxMessage(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4),
                reader.IsDBNull(5) ? null : reader.GetString(5))
            {
                TraceParent = reader.IsDBNull(6) ? null : reader.GetString(6),
            });
        }

        return rows;
    }

    public async Task MarkPublishedAsync(Guid id, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("UPDATE outbox SET published_at = @at WHERE id = @id");
        command.Parameters.AddWithValue("at", clock.GetUtcNow());
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(ct);
    }
}
