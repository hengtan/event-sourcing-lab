using Npgsql;

namespace Lab.Postgres;

/// <summary>Idempotent DDL for the reusable messaging tables. Every service owns its own copy in its own database.</summary>
public static class PostgresSchema
{
    public const string Messaging = """
        CREATE TABLE IF NOT EXISTS outbox (
            id uuid PRIMARY KEY,
            type text NOT NULL,
            payload text NOT NULL,
            key text NULL,
            created_at timestamptz NOT NULL,
            published_at timestamptz NULL,
            correlation_id text NULL);
        ALTER TABLE outbox ADD COLUMN IF NOT EXISTS correlation_id text NULL;
        ALTER TABLE outbox ADD COLUMN IF NOT EXISTS trace_parent text NULL;
        CREATE INDEX IF NOT EXISTS ix_outbox_pending ON outbox (created_at, id) WHERE published_at IS NULL;
        CREATE TABLE IF NOT EXISTS inbox (
            message_id uuid NOT NULL,
            consumer text NOT NULL,
            received_at timestamptz NOT NULL DEFAULT now(),
            PRIMARY KEY (message_id, consumer));
        """;

    public static async Task EnsureAsync(NpgsqlDataSource dataSource, CancellationToken ct, string? extraDdl = null)
    {
        await using var command = dataSource.CreateCommand(Messaging + (extraDdl ?? string.Empty));
        await command.ExecuteNonQueryAsync(ct);
    }
}
