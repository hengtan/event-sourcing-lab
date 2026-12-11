using System.Text.Json;
using Lab.Sagas;
using Npgsql;

namespace Lab.Sagas.Postgres;

public static class SagaSchema
{
    public const string Ddl = """
        CREATE TABLE IF NOT EXISTS sagas (
            id uuid PRIMARY KEY, name text NOT NULL, status text NOT NULL, next_step int NOT NULL, compensation_cursor int NOT NULL,
            context text NOT NULL, version int NOT NULL, failure_reason text NULL, history text NOT NULL, updated_at timestamptz NOT NULL, correlation_id text NULL);
        ALTER TABLE sagas ADD COLUMN IF NOT EXISTS correlation_id text NULL;
        ALTER TABLE sagas ADD COLUMN IF NOT EXISTS started_at timestamptz NULL;
        ALTER TABLE sagas ADD COLUMN IF NOT EXISTS timeline text NULL;
        CREATE INDEX IF NOT EXISTS ix_sagas_open ON sagas (updated_at) WHERE status IN ('Running', 'Compensating');
        CREATE INDEX IF NOT EXISTS ix_sagas_open_tenant ON sagas ((context::jsonb ->> 'TenantId')) WHERE status IN ('Running', 'Compensating');
        """;
}

/// <summary>The saga state is the only thing a crash must not lose, so it lives in a database and is saved with an optimistic version.</summary>
public sealed class PostgresSagaStateStore(NpgsqlDataSource dataSource) : ISagaStateStore
{
    public async Task<SagaInstance?> LoadAsync(Guid sagaId, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT name, status, next_step, compensation_cursor, context, version, failure_reason, history, updated_at, correlation_id, started_at, timeline FROM sagas WHERE id = @id");
        command.Parameters.AddWithValue("id", sagaId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new SagaInstance(
            sagaId, reader.GetString(0), Enum.Parse<SagaStatus>(reader.GetString(1)), reader.GetInt32(2), reader.GetInt32(3),
            reader.GetString(4), reader.GetInt32(5), reader.IsDBNull(6) ? null : reader.GetString(6),
            JsonSerializer.Deserialize<List<string>>(reader.GetString(7))!, reader.GetFieldValue<DateTimeOffset>(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
            reader.IsDBNull(11) ? [] : JsonSerializer.Deserialize<List<SagaHistoryEntry>>(reader.GetString(11)) ?? []);
    }

    public async Task<SagaInstance> SaveAsync(SagaInstance instance, CancellationToken ct)
    {
        var next = instance with { Version = instance.Version + 1 };
        await using var command = dataSource.CreateCommand(instance.Version == 0 ? Insert : Update);
        command.Parameters.AddWithValue("id", next.Id);
        command.Parameters.AddWithValue("name", next.Name);
        command.Parameters.AddWithValue("status", next.Status.ToString());
        command.Parameters.AddWithValue("next_step", next.NextStep);
        command.Parameters.AddWithValue("cursor", next.CompensationCursor);
        command.Parameters.AddWithValue("context", next.ContextJson);
        command.Parameters.AddWithValue("version", next.Version);
        command.Parameters.AddWithValue("failure", (object?)next.FailureReason ?? DBNull.Value);
        command.Parameters.AddWithValue("history", JsonSerializer.Serialize(next.History));
        command.Parameters.AddWithValue("at", next.UpdatedAt);
        command.Parameters.AddWithValue("correlation", (object?)next.CorrelationId ?? DBNull.Value);
        command.Parameters.AddWithValue("started", (object?)next.StartedAt ?? DBNull.Value);
        command.Parameters.AddWithValue("timeline", JsonSerializer.Serialize(next.Timeline ?? []));
        if (instance.Version > 0)
        {
            command.Parameters.AddWithValue("expected", instance.Version);
        }

        return await command.ExecuteNonQueryAsync(ct) == 1 ? next : throw new SagaConcurrencyException(instance.Id);
    }

    public async Task<IReadOnlyList<Guid>> ListOpenAsync(int limit, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT id FROM sagas WHERE status IN ('Running', 'Compensating') ORDER BY updated_at LIMIT @limit");
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    public async Task<int> CountOpenAsync(string? tenantId, int limit, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT count(*) FROM (SELECT 1 FROM sagas WHERE status IN ('Running', 'Compensating') " +
            (tenantId is null ? string.Empty : "AND (context::jsonb ->> 'TenantId') = @tenant ") + "LIMIT @limit) open");
        if (tenantId is not null)
        {
            command.Parameters.AddWithValue("tenant", tenantId);
        }

        command.Parameters.AddWithValue("limit", limit);
        return (int)(long)(await command.ExecuteScalarAsync(ct))!;
    }

    private const string Insert =
        "INSERT INTO sagas (id, name, status, next_step, compensation_cursor, context, version, failure_reason, history, updated_at, correlation_id, started_at, timeline) " +
        "VALUES (@id, @name, @status, @next_step, @cursor, @context, @version, @failure, @history, @at, @correlation, @started, @timeline) ON CONFLICT (id) DO NOTHING";

    private const string Update =
        "UPDATE sagas SET status = @status, next_step = @next_step, compensation_cursor = @cursor, failure_reason = @failure, " +
        "history = @history, timeline = @timeline, updated_at = @at, version = @version WHERE id = @id AND version = @expected";
}
