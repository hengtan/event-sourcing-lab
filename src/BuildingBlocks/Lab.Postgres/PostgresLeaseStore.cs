using Lab.Projections;
using Npgsql;

namespace Lab.Postgres;

/// <summary>
/// Leader leases as rows in Postgres. Acquire is one upsert that takes the row only when the current lease has expired and bumps the
/// token in the same statement, so the token can never repeat or go back, and expiry is judged by <c>clock_timestamp()</c> on the
/// database: replicas with drifting clocks still agree on who holds the lease.
/// </summary>
public sealed class PostgresLeaseStore(NpgsqlDataSource dataSource) : ILeaseStore
{
    private const long SchemaLock = 0x1EA5E;

    public const string Schema = """
        CREATE TABLE IF NOT EXISTS leader_leases (
            resource text PRIMARY KEY,
            holder text NOT NULL,
            token bigint NOT NULL,
            expires_at timestamptz NOT NULL);
        """;

    public const string AcquireSql = """
        INSERT INTO leader_leases AS l (resource, holder, token, expires_at)
        VALUES (@resource, @holder, 1, clock_timestamp() + @ttl)
        ON CONFLICT (resource) DO UPDATE
            SET holder = EXCLUDED.holder, token = l.token + 1, expires_at = EXCLUDED.expires_at
            WHERE l.expires_at <= clock_timestamp()
        RETURNING token
        """;

    public const string RenewSql = """
        UPDATE leader_leases SET expires_at = clock_timestamp() + @ttl
        WHERE resource = @resource AND holder = @holder AND token = @token AND expires_at > clock_timestamp()
        """;

    public const string ReleaseSql = """
        UPDATE leader_leases SET expires_at = clock_timestamp()
        WHERE resource = @resource AND holder = @holder AND token = @token
        """;

    private Task? _schema;

    private Task ReadyAsync()
    {
        var schema = _schema;
        if (schema is null || schema.IsFaulted || schema.IsCanceled)
        {
            _schema = schema = EnsureAsync(CancellationToken.None);
        }

        return schema;
    }

    private async Task EnsureAsync(CancellationToken ct)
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

    public async Task<LeaseGrant?> TryAcquireAsync(string resource, string holder, TimeSpan ttl, CancellationToken ct)
    {
        await ReadyAsync();
        await using var command = dataSource.CreateCommand(AcquireSql);
        command.Parameters.AddWithValue("resource", resource);
        command.Parameters.AddWithValue("holder", holder);
        command.Parameters.AddWithValue("ttl", ttl);
        return await command.ExecuteScalarAsync(ct) is long token ? new LeaseGrant(resource, holder, token) : null;
    }

    public async Task<bool> RenewAsync(LeaseGrant grant, TimeSpan ttl, CancellationToken ct)
    {
        await ReadyAsync();
        await using var command = dataSource.CreateCommand(RenewSql);
        Bind(command, grant);
        command.Parameters.AddWithValue("ttl", ttl);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task ReleaseAsync(LeaseGrant grant, CancellationToken ct)
    {
        await ReadyAsync();
        await using var command = dataSource.CreateCommand(ReleaseSql);
        Bind(command, grant);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static void Bind(NpgsqlCommand command, LeaseGrant grant)
    {
        command.Parameters.AddWithValue("resource", grant.Resource);
        command.Parameters.AddWithValue("holder", grant.Holder);
        command.Parameters.AddWithValue("token", grant.Token);
    }
}
