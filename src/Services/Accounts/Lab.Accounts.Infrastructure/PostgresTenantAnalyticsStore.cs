using Lab.Accounts.Application;
using Lab.Postgres;
using Npgsql;

namespace Lab.Accounts.Infrastructure;

/// <summary>
/// The tenant analytics read model on Postgres. Every row is one tenant, one currency, one time zone, one ISO week of that zone and one
/// movement type, kept per projection so the account and the hot shard sources can be rebuilt apart. The checkpoint row is locked and
/// moved in the same transaction as the increment, so a redelivered event finds its position already taken and adds nothing.
/// <para>
/// The weeks used to be cut in UTC in analytics_weekly, checkpointed in analytics_checkpoints. Those tables are left as they are and nothing
/// reads them; the zoned tables start with no checkpoint, so the projection refills them from the first event on its next start.
/// </para>
/// </summary>
public sealed class PostgresTenantAnalyticsStore(NpgsqlDataSource dataSource) : ITenantAnalyticsStore
{
    private const long SchemaLock = 0xA7A1C5;

    public const string Schema = """
        CREATE TABLE IF NOT EXISTS analytics_streams (
            projection text NOT NULL,
            stream_key text NOT NULL,
            tenant_id text NOT NULL,
            currency char(3) NOT NULL,
            PRIMARY KEY (projection, stream_key));
        CREATE TABLE IF NOT EXISTS analytics_weeks (
            tenant_id text NOT NULL,
            currency char(3) NOT NULL,
            time_zone text NOT NULL,
            iso_year int NOT NULL,
            iso_week int NOT NULL,
            week_start date NOT NULL,
            movement text NOT NULL,
            projection text NOT NULL,
            movements bigint NOT NULL,
            total_minor bigint NOT NULL,
            last_at timestamptz NOT NULL,
            PRIMARY KEY (tenant_id, currency, time_zone, iso_year, iso_week, movement, projection));
        CREATE INDEX IF NOT EXISTS ix_analytics_weeks_range ON analytics_weeks (tenant_id, currency, time_zone, week_start);
        CREATE INDEX IF NOT EXISTS ix_analytics_weeks_projection ON analytics_weeks (projection);
        CREATE TABLE IF NOT EXISTS analytics_week_checkpoints (
            projection text PRIMARY KEY,
            position bigint NOT NULL);
        ALTER TABLE analytics_week_checkpoints ADD COLUMN IF NOT EXISTS fence bigint NOT NULL DEFAULT 0;
        """;

    public const string ReadSql = """
        SELECT iso_year, iso_week, movement, sum(movements)::bigint, sum(total_minor)::bigint, max(last_at)
        FROM analytics_weeks
        WHERE tenant_id = @tenant AND currency = @currency AND time_zone = @zone AND week_start BETWEEN @from AND @to
        GROUP BY iso_year, iso_week, movement
        """;

    private Task? _schema;

    private Task ReadyAsync()
    {
        var schema = _schema;
        if (schema is null || schema.IsFaulted || schema.IsCanceled)
        {
            _schema = schema = EnsureAsync(dataSource, CancellationToken.None);
        }

        return schema;
    }

    public static async Task EnsureAsync(NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, tx))
        {
            gate.Parameters.AddWithValue("key", SchemaLock);
            await gate.ExecuteNonQueryAsync(ct);
        }

        await using (var ddl = new NpgsqlCommand(Schema, connection, tx))
        {
            await ddl.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task<AnalyticsSource?> StreamAsync(string projection, string streamKey, CancellationToken ct)
    {
        await ReadyAsync();
        await using var command = dataSource.CreateCommand(
            "SELECT stream_key, tenant_id, currency FROM analytics_streams WHERE projection = @projection AND stream_key = @key");
        command.Parameters.AddWithValue("projection", projection);
        command.Parameters.AddWithValue("key", streamKey);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new AnalyticsSource(reader.GetString(0), reader.GetString(1), reader.GetString(2)) : null;
    }

    public async Task ApplyAsync(string projection, long position, AnalyticsSource? opened, AnalyticsMovement? movement, CancellationToken ct)
    {
        await ReadyAsync();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PostgresCheckpointFence.ClaimAsync(connection, tx, "analytics_week_checkpoints", projection, ct);

        await using (var seed = new NpgsqlCommand(
            "INSERT INTO analytics_week_checkpoints (projection, position) VALUES (@projection, -1) ON CONFLICT (projection) DO NOTHING", connection, tx))
        {
            seed.Parameters.AddWithValue("projection", projection);
            await seed.ExecuteNonQueryAsync(ct);
        }

        await using (var claim = new NpgsqlCommand(
            "UPDATE analytics_week_checkpoints SET position = @position WHERE projection = @projection AND position < @position", connection, tx))
        {
            claim.Parameters.AddWithValue("projection", projection);
            claim.Parameters.AddWithValue("position", position);
            if (await claim.ExecuteNonQueryAsync(ct) == 0)
            {
                await tx.RollbackAsync(ct);
                return;
            }
        }

        if (opened is not null)
        {
            await using var stream = new NpgsqlCommand("""
                INSERT INTO analytics_streams (projection, stream_key, tenant_id, currency) VALUES (@projection, @key, @tenant, @currency)
                ON CONFLICT (projection, stream_key) DO NOTHING
                """, connection, tx);
            stream.Parameters.AddWithValue("projection", projection);
            stream.Parameters.AddWithValue("key", opened.StreamKey);
            stream.Parameters.AddWithValue("tenant", opened.TenantId);
            stream.Parameters.AddWithValue("currency", opened.Currency);
            await stream.ExecuteNonQueryAsync(ct);
        }

        if (movement is not null)
        {
            await using var upsert = new NpgsqlCommand("""
                INSERT INTO analytics_weeks (tenant_id, currency, time_zone, iso_year, iso_week, week_start, movement, projection, movements, total_minor, last_at)
                VALUES (@tenant, @currency, @zone, @year, @week, @start, @movement, @projection, 1, @amount, @at)
                ON CONFLICT (tenant_id, currency, time_zone, iso_year, iso_week, movement, projection) DO UPDATE SET
                    movements = analytics_weeks.movements + 1,
                    total_minor = analytics_weeks.total_minor + EXCLUDED.total_minor,
                    last_at = GREATEST(analytics_weeks.last_at, EXCLUDED.last_at)
                """, connection, tx);
            upsert.Parameters.AddWithValue("tenant", movement.TenantId);
            upsert.Parameters.AddWithValue("currency", movement.Currency);
            upsert.Parameters.AddWithValue("zone", movement.TimeZone);
            upsert.Parameters.AddWithValue("year", movement.Week.Year);
            upsert.Parameters.AddWithValue("week", movement.Week.Week);
            upsert.Parameters.AddWithValue("start", movement.Week.Start);
            upsert.Parameters.AddWithValue("movement", movement.Type);
            upsert.Parameters.AddWithValue("projection", projection);
            upsert.Parameters.AddWithValue("amount", movement.AmountMinor);
            upsert.Parameters.AddWithValue("at", movement.At.ToUniversalTime());
            await upsert.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<AnalyticsCell>> ReadAsync(string tenantId, string currency, string timeZone, DateOnly fromStart, DateOnly toStart, CancellationToken ct)
    {
        await ReadyAsync();
        await using var command = dataSource.CreateCommand(ReadSql);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("currency", currency);
        command.Parameters.AddWithValue("zone", timeZone);
        command.Parameters.AddWithValue("from", fromStart);
        command.Parameters.AddWithValue("to", toStart);
        var cells = new List<AnalyticsCell>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            cells.Add(new AnalyticsCell(
                tenantId, currency, timeZone, new IsoWeek(reader.GetInt32(0), reader.GetInt32(1)), reader.GetString(2), reader.GetInt64(3), reader.GetInt64(4),
                new DateTimeOffset(reader.GetDateTime(5), TimeSpan.Zero)));
        }

        return cells;
    }

    public async Task<DateTimeOffset?> LastMovementAtAsync(string tenantId, string currency, string timeZone, CancellationToken ct)
    {
        await ReadyAsync();
        await using var command = dataSource.CreateCommand(
            "SELECT max(last_at) FROM analytics_weeks WHERE tenant_id = @tenant AND currency = @currency AND time_zone = @zone");
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("currency", currency);
        command.Parameters.AddWithValue("zone", timeZone);
        return await command.ExecuteScalarAsync(ct) is DateTime at ? new DateTimeOffset(at, TimeSpan.Zero) : null;
    }

    public async Task<long?> GetCheckpointAsync(string projection, CancellationToken ct)
    {
        await ReadyAsync();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PostgresCheckpointFence.ClaimAsync(connection, tx, "analytics_week_checkpoints", projection, ct);
        await using var command = new NpgsqlCommand(
            "SELECT position FROM analytics_week_checkpoints WHERE projection = @projection AND position >= 0", connection, tx);
        command.Parameters.AddWithValue("projection", projection);
        var position = await command.ExecuteScalarAsync(ct) is long p ? p : (long?)null;
        await tx.CommitAsync(ct);
        return position;
    }

    public async Task ResetAsync(string projection, CancellationToken ct)
    {
        await ReadyAsync();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PostgresCheckpointFence.ClaimAsync(connection, tx, "analytics_week_checkpoints", projection, ct);
        await using (var command = new NpgsqlCommand("""
            DELETE FROM analytics_weeks WHERE projection = @projection;
            DELETE FROM analytics_streams WHERE projection = @projection;
            UPDATE analytics_week_checkpoints SET position = -1 WHERE projection = @projection;
            """, connection, tx))
        {
            command.Parameters.AddWithValue("projection", projection);
            await command.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }
}
