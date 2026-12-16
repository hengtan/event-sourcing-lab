using Npgsql;
using NpgsqlTypes;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// The idempotency record in the same database as the book. A key is reserved with INSERT ... ON CONFLICT and its lease is renewed while the
/// route runs (see <see cref="LeaseHeartbeat"/>), so a retry gets 409 while the holder is alive. A holder that stops renewing for a whole lease,
/// because it died or lost the database, can be overtaken while it still runs; from then on it can neither record a journal nor complete the
/// key, and the deterministic journal references and aggregate ids keep the money from moving twice. Every journal posted under the reservation is added to the row inside the journal's own transaction (see
/// <see cref="PostgresJournalStore"/>), so the key and the money it moved are committed together or not at all. The full response is stored
/// when the route succeeds and answers every retry until the retention ends; only the sweeper deletes it, and never a key in progress.
/// </summary>
public sealed class PostgresLedgerIdempotencyStore(NpgsqlDataSource dataSource, TimeProvider time, LedgerIdempotencyOptions options) : ILedgerIdempotencyStore
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS ledger_idempotency (
            tenant_id text NOT NULL,
            caller text NOT NULL,
            route text NOT NULL,
            idem_key text NOT NULL,
            request_hash text NOT NULL,
            status text NOT NULL CHECK (status IN ('in_progress', 'completed')),
            token uuid NOT NULL,
            journal_references text[] NOT NULL DEFAULT '{}',
            response_status int,
            response_location text,
            response_content_type text,
            response_body bytea,
            created_at timestamptz NOT NULL,
            locked_until timestamptz NOT NULL,
            completed_at timestamptz,
            expires_at timestamptz,
            PRIMARY KEY (tenant_id, caller, route, idem_key),
            CONSTRAINT ledger_idempotency_completed_has_response
                CHECK ((status = 'completed') = (response_status IS NOT NULL AND response_body IS NOT NULL AND expires_at IS NOT NULL)));
        CREATE INDEX IF NOT EXISTS ix_ledger_idempotency_expiry ON ledger_idempotency (expires_at) WHERE status = 'completed';
        """;

    private const string Key = "tenant_id = @tenant AND caller = @caller AND route = @route AND idem_key = @key";

    private const int MaxRounds = 4;

    private const int SchemaLockClass = 7302;
    private const int SchemaLockId = 1;

    /// <summary>Runs the schema under a transaction-wide advisory lock, so replicas starting together do not race on the same DDL.</summary>
    public static async Task EnsureAsync(NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@c, @i)", connection, transaction))
        {
            lockCommand.Parameters.AddWithValue("c", SchemaLockClass);
            lockCommand.Parameters.AddWithValue("i", SchemaLockId);
            await lockCommand.ExecuteNonQueryAsync(ct);
        }

        await using (var command = new NpgsqlCommand(Schema, connection, transaction))
        {
            await command.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Inside the journal's transaction: adds <paramref name="reference"/> to the reservation <paramref name="token"/> still holds. False when the
    /// reservation is gone or another request took it over, and the caller then rolls the journal back.
    /// </summary>
    public static async Task<bool> RecordJournalAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, IdempotencyOwner owner, Guid token, string reference, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            $"""
            UPDATE ledger_idempotency
               SET journal_references = CASE WHEN @ref = ANY (journal_references) THEN journal_references ELSE array_append(journal_references, @ref) END
             WHERE {Key} AND token = @token AND status = 'in_progress'
            """, connection, transaction);
        Bind(command, owner);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("ref", reference);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<Reservation> ReserveAsync(IdempotencyOwner owner, string requestHash, CancellationToken ct)
    {
        for (var round = 0; round < MaxRounds; round++)
        {
            var now = time.GetUtcNow();
            var token = Guid.NewGuid();
            await using (var insert = dataSource.CreateCommand(
                """
                INSERT INTO ledger_idempotency (tenant_id, caller, route, idem_key, request_hash, status, token, created_at, locked_until)
                VALUES (@tenant, @caller, @route, @key, @hash, 'in_progress', @token, @now, @until)
                ON CONFLICT (tenant_id, caller, route, idem_key) DO NOTHING
                """))
            {
                Bind(insert, owner);
                insert.Parameters.AddWithValue("hash", requestHash);
                insert.Parameters.AddWithValue("token", token);
                insert.Parameters.AddWithValue("now", now);
                insert.Parameters.AddWithValue("until", now + options.Lease);
                if (await insert.ExecuteNonQueryAsync(ct) == 1)
                {
                    return new Reservation(ReservationState.Started, token);
                }
            }

            var existing = await ReadAsync(owner, ct);
            if (existing is null)
            {
                continue;
            }

            var expired = existing.ExpiresAt is { } expiresAt && expiresAt <= now;
            if (!expired && existing.Hash != requestHash)
            {
                return new Reservation(ReservationState.PayloadMismatch, Guid.Empty);
            }

            if (!expired && existing.Response is not null)
            {
                return new Reservation(ReservationState.Completed, existing.Token, existing.Response);
            }

            if (!expired && existing.LockedUntil > now)
            {
                return new Reservation(ReservationState.InProgress, existing.Token, RetryAfter: existing.LockedUntil - now);
            }

            if (await TakeOverAsync(owner, existing.Token, requestHash, token, now, expired, ct))
            {
                return new Reservation(ReservationState.Started, token);
            }
        }

        return new Reservation(ReservationState.InProgress, Guid.Empty, RetryAfter: options.Lease);
    }

    /// <summary>
    /// Takes a key whose holder let its lease run out, or whose retention ended. A key in progress keeps the journals already posted under it;
    /// an expired key starts clean. The update only lands if nobody took the key in between.
    /// </summary>
    private async Task<bool> TakeOverAsync(IdempotencyOwner owner, Guid seen, string requestHash, Guid token, DateTimeOffset now, bool expired, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            UPDATE ledger_idempotency
               SET token = @token, locked_until = @until, request_hash = @hash, status = 'in_progress',
                   journal_references = CASE WHEN @expired THEN ARRAY[]::text[] ELSE journal_references END,
                   created_at = CASE WHEN @expired THEN @now ELSE created_at END,
                   response_status = NULL, response_location = NULL, response_content_type = NULL, response_body = NULL,
                   completed_at = NULL, expires_at = NULL
             WHERE {Key} AND token = @seen
            """);
        Bind(command, owner);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("seen", seen);
        command.Parameters.AddWithValue("hash", requestHash);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("until", now + options.Lease);
        command.Parameters.AddWithValue("expired", expired);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> CompleteAsync(IdempotencyOwner owner, Guid token, StoredResponse response, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var command = dataSource.CreateCommand(
            $"""
            UPDATE ledger_idempotency
               SET status = 'completed', response_status = @status, response_location = @location, response_content_type = @type,
                   response_body = @body, completed_at = @now, expires_at = @expires
             WHERE {Key} AND token = @token AND status = 'in_progress'
            """);
        Bind(command, owner);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("status", response.Status);
        command.Parameters.Add(new NpgsqlParameter("location", NpgsqlDbType.Text) { Value = (object?)response.Location ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("type", NpgsqlDbType.Text) { Value = (object?)response.ContentType ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("body", NpgsqlDbType.Bytea) { Value = response.Body });
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("expires", now + options.Retention);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> RenewAsync(IdempotencyOwner owner, Guid token, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            $"UPDATE ledger_idempotency SET locked_until = @until WHERE {Key} AND token = @token AND status = 'in_progress'");
        Bind(command, owner);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("until", time.GetUtcNow() + options.Lease);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<Reservation> InspectAsync(IdempotencyOwner owner, string requestHash, CancellationToken ct) =>
        await ReadAsync(owner, ct) is { } row
            ? LedgerIdempotencyAnswers.Inspect(row.Hash, row.Token, row.Response, row.LockedUntil, requestHash, time.GetUtcNow())
            : LedgerIdempotencyAnswers.Unknown;

    public async Task<bool> ReleaseAsync(IdempotencyOwner owner, Guid token, CancellationToken ct)
    {
        await using (var keep = dataSource.CreateCommand(
            $"""
            UPDATE ledger_idempotency SET locked_until = @now
             WHERE {Key} AND token = @token AND status = 'in_progress' AND cardinality(journal_references) > 0
            """))
        {
            Bind(keep, owner);
            keep.Parameters.AddWithValue("token", token);
            keep.Parameters.AddWithValue("now", time.GetUtcNow());
            if (await keep.ExecuteNonQueryAsync(ct) == 1)
            {
                return true;
            }
        }

        await using var forget = dataSource.CreateCommand(
            $"DELETE FROM ledger_idempotency WHERE {Key} AND token = @token AND status = 'in_progress' AND cardinality(journal_references) = 0");
        Bind(forget, owner);
        forget.Parameters.AddWithValue("token", token);
        return await forget.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<int> SweepAsync(DateTimeOffset now, int max, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            """
            DELETE FROM ledger_idempotency
             WHERE ctid IN (SELECT ctid FROM ledger_idempotency WHERE status = 'completed' AND expires_at <= @now LIMIT @max)
               AND status = 'completed'
            """);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("max", max);
        return await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The journals posted under a key, for tests and operators: what a key in progress already moved.</summary>
    public async Task<IReadOnlyList<string>?> JournalsOfAsync(IdempotencyOwner owner, CancellationToken ct) =>
        (await ReadAsync(owner, ct))?.Journals;

    private sealed record Row(string Hash, Guid Token, DateTimeOffset LockedUntil, DateTimeOffset? ExpiresAt, StoredResponse? Response, IReadOnlyList<string> Journals);

    private async Task<Row?> ReadAsync(IdempotencyOwner owner, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT request_hash, token, locked_until, expires_at, response_status, response_location, response_content_type, response_body, journal_references
              FROM ledger_idempotency WHERE {Key}
            """);
        Bind(command, owner);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        var response = reader.IsDBNull(4)
            ? null
            : new StoredResponse(
                reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetFieldValue<byte[]>(7));
        return new Row(
            reader.GetString(0),
            reader.GetGuid(1),
            reader.GetFieldValue<DateTimeOffset>(2),
            reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
            response,
            reader.GetFieldValue<string[]>(8));
    }

    private static void Bind(NpgsqlCommand command, IdempotencyOwner owner)
    {
        command.Parameters.AddWithValue("tenant", owner.TenantId);
        command.Parameters.AddWithValue("caller", owner.Caller);
        command.Parameters.AddWithValue("route", owner.Route);
        command.Parameters.AddWithValue("key", owner.Key);
    }
}
