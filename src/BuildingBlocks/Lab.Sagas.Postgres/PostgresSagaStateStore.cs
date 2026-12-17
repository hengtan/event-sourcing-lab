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
        CREATE INDEX IF NOT EXISTS ix_sagas_parked ON sagas (name, updated_at) WHERE status = 'NeedsAttention';
        """;
}

/// <summary>How many sagas hold unsettled work and since when the oldest of them has. OldestSince is null when there is none.</summary>
public sealed record UnsettledSagas(int Count, DateTimeOffset? OldestSince);

/// <summary>The saga state is the only thing a crash must not lose, so it lives in a database and is saved with an optimistic version.</summary>
public sealed class PostgresSagaStateStore(NpgsqlDataSource dataSource) : ISagaStateStore
{
    private const string Columns = "id, name, status, next_step, compensation_cursor, context, version, failure_reason, history, updated_at, correlation_id, started_at, timeline";

    private const string UnsettledFilter = """
        name = @name AND (
            (status = 'Running' AND next_step > 0 AND next_step <= @settles)
            OR (status = 'Compensating' AND compensation_cursor >= 0)
            OR (status = 'NeedsAttention' AND (compensation_cursor >= 0 OR next_step <= @settles)))
        """;

    public async Task<SagaInstance?> LoadAsync(Guid sagaId, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM sagas WHERE id = @id");
        command.Parameters.AddWithValue("id", sagaId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    public async Task<SagaInstance> SaveAsync(SagaInstance instance, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand();
        return await SaveAsync(command, instance, ct);
    }

    /// <summary>Reads a saga and locks its row until <paramref name="transaction"/> ends, so a change and the record of who asked for it commit together.</summary>
    public static async Task<SagaInstance?> LoadForUpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid sagaId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM sagas WHERE id = @id FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("id", sagaId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    /// <summary>The optimistic save inside a transaction the caller owns.</summary>
    public static async Task<SagaInstance> SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SagaInstance instance, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(null, connection, transaction);
        return await SaveAsync(command, instance, ct);
    }

    /// <summary>
    /// How many sagas of one definition hold unsettled work, and since when the oldest of them has. It asks the same question as
    /// <see cref="SagaDefinition{TContext}.IsUnsettled"/>, in SQL, so it can count every row without reading them.
    /// </summary>
    public async Task<UnsettledSagas> CountUnsettledAsync<TContext>(SagaDefinition<TContext> definition, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand($"SELECT count(*), min(coalesce(started_at, updated_at)) FROM sagas WHERE {UnsettledFilter}");
        command.Parameters.AddWithValue("name", definition.Name);
        command.Parameters.AddWithValue("settles", definition.SettlesAt);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new UnsettledSagas((int)reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1));
    }

    /// <summary>
    /// The sagas of one definition that hold unsettled work, oldest first, optionally only those whose context names <paramref name="tenantId"/>.
    /// Every row is checked again with the definition, so the SQL filter can only narrow what is read, never add to it.
    /// </summary>
    public async Task<IReadOnlyList<SagaInstance>> ListUnsettledAsync<TContext>(
        SagaDefinition<TContext> definition, string? tenantId, int limit, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT {Columns} FROM sagas WHERE {UnsettledFilter} " +
            "AND (@tenant::text IS NULL OR lower(coalesce(context::jsonb ->> 'TenantId', 'default')) = @tenant::text) " +
            "ORDER BY coalesce(started_at, updated_at), id LIMIT @limit");
        command.Parameters.AddWithValue("name", definition.Name);
        command.Parameters.AddWithValue("settles", definition.SettlesAt);
        command.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)tenantId?.ToLowerInvariant() ?? DBNull.Value });
        command.Parameters.AddWithValue("limit", limit);
        return [.. (await ReadAllAsync(command, ct)).Where(definition.IsUnsettled)];
    }

    /// <summary>The sagas of one definition parked in NeedsAttention, oldest first.</summary>
    public async Task<IReadOnlyList<SagaInstance>> ListParkedAsync(string name, int limit, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT {Columns} FROM sagas WHERE name = @name AND status = 'NeedsAttention' ORDER BY updated_at, id LIMIT @limit");
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("limit", limit);
        return await ReadAllAsync(command, ct);
    }

    public async Task<int> CountParkedAsync(string name, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT count(*) FROM sagas WHERE name = @name AND status = 'NeedsAttention'");
        command.Parameters.AddWithValue("name", name);
        return (int)(long)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task<IReadOnlyList<SagaInstance>> ReadAllAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        var found = new List<SagaInstance>();
        while (await reader.ReadAsync(ct))
        {
            found.Add(Read(reader));
        }

        return found;
    }

    private static SagaInstance Read(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0), reader.GetString(1), Enum.Parse<SagaStatus>(reader.GetString(2)), reader.GetInt32(3), reader.GetInt32(4),
            reader.GetString(5), reader.GetInt32(6), reader.IsDBNull(7) ? null : reader.GetString(7),
            JsonSerializer.Deserialize<List<string>>(reader.GetString(8))!, reader.GetFieldValue<DateTimeOffset>(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
            reader.IsDBNull(12) ? [] : JsonSerializer.Deserialize<List<SagaHistoryEntry>>(reader.GetString(12)) ?? []);

    private static async Task<SagaInstance> SaveAsync(NpgsqlCommand command, SagaInstance instance, CancellationToken ct)
    {
        var next = instance with { Version = instance.Version + 1 };
        command.CommandText = instance.Version == 0 ? Insert : Update;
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
