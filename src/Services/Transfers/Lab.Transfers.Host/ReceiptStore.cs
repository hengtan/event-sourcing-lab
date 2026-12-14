using Npgsql;

namespace Lab.Transfers.Host;

public sealed record StoredReceipt(Guid TransferId, string Tenant, string Owner, string Code, DateTimeOffset IssuedAt);

/// <summary>
/// Keeps one receipt code per transfer. The transfer id is the primary key, so a retry with the same Idempotency-Key reads the code it got
/// the first time, and two racing requests end with one row. The sequence comes from a per-tenant counter row taken inside the same
/// transaction, so it has no gaps and no repeats. The unique index on (tenant, code) is the last word: if a code is already taken, which only
/// happens after the key changes, the transaction rolls back to a savepoint and tries the next sequence.
/// </summary>
public sealed class ReceiptStore(NpgsqlDataSource dataSource, ReceiptCodes codes, TimeProvider clock)
{
    public const string Ddl = """
        CREATE TABLE IF NOT EXISTS receipt_counters (tenant text PRIMARY KEY, last bigint NOT NULL);
        CREATE TABLE IF NOT EXISTS transfer_receipts (
            transfer_id uuid PRIMARY KEY,
            tenant text NOT NULL,
            owner text NOT NULL,
            sequence bigint NOT NULL,
            code text NOT NULL,
            issued_at timestamptz NOT NULL,
            UNIQUE (tenant, code),
            UNIQUE (tenant, sequence));
        """;

    private const int MaxAttempts = 8;
    private const string UniqueViolation = "23505";

    /// <summary>Returns the code of this transfer, issuing it on the first call. Null when the transfer id already has a receipt of another tenant or owner.</summary>
    public async Task<string?> AssignAsync(Guid transferId, string tenant, string owner, CancellationToken ct)
    {
        tenant = ReceiptCodes.NormalizeTenant(tenant);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        if (await FindAsync(connection, transferId, ct) is { } existing)
        {
            return Owned(existing, tenant, owner);
        }

        await using var transaction = await connection.BeginTransactionAsync(ct);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var sequence = await NextAsync(connection, transaction, tenant, ct);
            var code = codes.Encode(tenant, sequence);
            await transaction.SaveAsync("code", ct);
            try
            {
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO transfer_receipts (transfer_id, tenant, owner, sequence, code, issued_at)
                    VALUES (@id, @tenant, @owner, @sequence, @code, @at) ON CONFLICT (transfer_id) DO NOTHING
                    """, connection, transaction);
                insert.Parameters.AddWithValue("id", transferId);
                insert.Parameters.AddWithValue("tenant", tenant);
                insert.Parameters.AddWithValue("owner", owner);
                insert.Parameters.AddWithValue("sequence", sequence);
                insert.Parameters.AddWithValue("code", code);
                insert.Parameters.AddWithValue("at", clock.GetUtcNow());
                if (await insert.ExecuteNonQueryAsync(ct) == 1)
                {
                    await transaction.CommitAsync(ct);
                    return code;
                }

                await transaction.RollbackAsync(ct);
                return await FindAsync(connection, transferId, ct) is { } raced ? Owned(raced, tenant, owner) : null;
            }
            catch (PostgresException ex) when (ex.SqlState == UniqueViolation)
            {
                await transaction.RollbackAsync("code", ct);
            }
        }

        throw new InvalidOperationException($"No free receipt code after {MaxAttempts} attempts.");
    }

    public async Task<StoredReceipt?> FindByTransferAsync(Guid transferId, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        return await FindAsync(connection, transferId, ct);
    }

    public async Task<StoredReceipt?> FindByCodeAsync(string tenant, string code, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT transfer_id, tenant, owner, code, issued_at FROM transfer_receipts WHERE tenant = @tenant AND code = @code");
        command.Parameters.AddWithValue("tenant", ReceiptCodes.NormalizeTenant(tenant));
        command.Parameters.AddWithValue("code", code);
        return await ReadAsync(command, ct);
    }

    private static string? Owned(StoredReceipt receipt, string tenant, string owner) =>
        receipt.Tenant == tenant && receipt.Owner == owner ? receipt.Code : null;

    private static async Task<long> NextAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string tenant, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO receipt_counters (tenant, last) VALUES (@tenant, 1)
            ON CONFLICT (tenant) DO UPDATE SET last = receipt_counters.last + 1 RETURNING last
            """, connection, transaction);
        command.Parameters.AddWithValue("tenant", tenant);
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task<StoredReceipt?> FindAsync(NpgsqlConnection connection, Guid transferId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT transfer_id, tenant, owner, code, issued_at FROM transfer_receipts WHERE transfer_id = @id", connection);
        command.Parameters.AddWithValue("id", transferId);
        return await ReadAsync(command, ct);
    }

    private static async Task<StoredReceipt?> ReadAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new StoredReceipt(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4))
            : null;
    }
}
