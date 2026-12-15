using Lab.Accounts.Application;
using Npgsql;

namespace Lab.Accounts.Infrastructure;

/// <summary>
/// KYC document rows in Postgres. Every status move is one UPDATE whose WHERE names the status it leaves (and, for the scan, the attempt
/// the worker holds), so a repeated or late move changes no row. The quota check and the insert share a transaction that first takes an
/// advisory lock on the customer, which serialises concurrent starts of the same customer and nobody else.
/// </summary>
public sealed class PostgresKycDocumentStore(NpgsqlDataSource dataSource) : IKycDocumentStore
{
    private const long SchemaLock = 0x4B5943;

    public const string Schema = """
        CREATE TABLE IF NOT EXISTS kyc_documents (
            id uuid PRIMARY KEY,
            tenant_id text NOT NULL,
            holder_id uuid NOT NULL,
            idempotency_key text NOT NULL,
            fingerprint text NOT NULL,
            kind text NOT NULL,
            file_name text NOT NULL,
            content_type text NOT NULL,
            size_bytes bigint NOT NULL CHECK (size_bytes > 0),
            part_size bigint NOT NULL,
            part_count integer NOT NULL,
            object_key text NOT NULL,
            upload_id text NOT NULL,
            created_at timestamptz NOT NULL,
            upload_expires_at timestamptz NOT NULL,
            status text NOT NULL CHECK (status IN ('uploading', 'pending', 'scanning', 'verified', 'rejected', 'expired')),
            scan_attempts integer NOT NULL DEFAULT 0,
            lease_until timestamptz NULL,
            uploaded_at timestamptz NULL,
            decided_at timestamptz NULL,
            rejection_code text NULL,
            rejection_message text NULL,
            UNIQUE (tenant_id, holder_id, idempotency_key));
        CREATE INDEX IF NOT EXISTS ix_kyc_documents_customer ON kyc_documents (tenant_id, holder_id, status);
        CREATE INDEX IF NOT EXISTS ix_kyc_documents_scan ON kyc_documents (status, lease_until, uploaded_at) WHERE status IN ('pending', 'scanning');
        CREATE INDEX IF NOT EXISTS ix_kyc_documents_stale ON kyc_documents (upload_expires_at) WHERE status = 'uploading';
        """;

    private const string Columns =
        "id, tenant_id, holder_id, idempotency_key, fingerprint, kind, file_name, content_type, size_bytes, part_size, part_count, object_key, " +
        "upload_id, created_at, upload_expires_at, status, scan_attempts, lease_until, uploaded_at, decided_at, rejection_code, rejection_message";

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

    public async Task<KycDocument?> GetAsync(Guid id, CancellationToken ct)
    {
        await ReadyAsync();
        await using var command = dataSource.CreateCommand($"SELECT {Columns} FROM kyc_documents WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await SingleAsync(command, ct);
    }

    public async Task<KycDocument?> FindByKeyAsync(string tenantId, Guid holderId, string idempotencyKey, CancellationToken ct)
    {
        await ReadyAsync();
        await using var command = dataSource.CreateCommand(
            $"SELECT {Columns} FROM kyc_documents WHERE tenant_id = @tenant AND holder_id = @holder AND idempotency_key = @key");
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("holder", holderId);
        command.Parameters.AddWithValue("key", idempotencyKey);
        return await SingleAsync(command, ct);
    }

    public async Task<KycCreateResult> CreateAsync(KycDocument document, int maxDocuments, long maxBytes, CancellationToken ct)
    {
        await ReadyAsync();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@customer, 0))", connection, tx))
        {
            gate.Parameters.AddWithValue("customer", $"kyc:{document.TenantId}:{document.HolderId}");
            await gate.ExecuteNonQueryAsync(ct);
        }

        KycDocument? existing;
        await using (var find = new NpgsqlCommand(
            $"SELECT {Columns} FROM kyc_documents WHERE tenant_id = @tenant AND holder_id = @holder AND idempotency_key = @key", connection, tx))
        {
            find.Parameters.AddWithValue("tenant", document.TenantId);
            find.Parameters.AddWithValue("holder", document.HolderId);
            find.Parameters.AddWithValue("key", document.IdempotencyKey);
            existing = await SingleAsync(find, ct);
        }

        KycUsage usage;
        await using (var count = new NpgsqlCommand(
            "SELECT count(*)::int, coalesce(sum(size_bytes), 0)::bigint FROM kyc_documents " +
            "WHERE tenant_id = @tenant AND holder_id = @holder AND status IN ('uploading', 'pending', 'scanning', 'verified')", connection, tx))
        {
            count.Parameters.AddWithValue("tenant", document.TenantId);
            count.Parameters.AddWithValue("holder", document.HolderId);
            await using var reader = await count.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            usage = new KycUsage(reader.GetInt32(0), reader.GetInt64(1));
        }

        if (existing is not null)
        {
            await tx.CommitAsync(ct);
            return new KycCreateResult(KycCreateOutcome.Existing, existing, usage);
        }

        if (usage.Documents + 1 > maxDocuments || usage.Bytes + document.SizeBytes > maxBytes)
        {
            await tx.CommitAsync(ct);
            return new KycCreateResult(KycCreateOutcome.QuotaExceeded, null, usage);
        }

        await using (var insert = new NpgsqlCommand($"""
            INSERT INTO kyc_documents ({Columns}) VALUES (
                @id, @tenant, @holder, @key, @fingerprint, @kind, @file_name, @content_type, @size_bytes, @part_size, @part_count, @object_key,
                @upload_id, @created_at, @upload_expires_at, @status, 0, NULL, NULL, NULL, NULL, NULL)
            """, connection, tx))
        {
            insert.Parameters.AddWithValue("id", document.Id);
            insert.Parameters.AddWithValue("tenant", document.TenantId);
            insert.Parameters.AddWithValue("holder", document.HolderId);
            insert.Parameters.AddWithValue("key", document.IdempotencyKey);
            insert.Parameters.AddWithValue("fingerprint", document.Fingerprint);
            insert.Parameters.AddWithValue("kind", document.Kind);
            insert.Parameters.AddWithValue("file_name", document.FileName);
            insert.Parameters.AddWithValue("content_type", document.ContentType);
            insert.Parameters.AddWithValue("size_bytes", document.SizeBytes);
            insert.Parameters.AddWithValue("part_size", document.PartSize);
            insert.Parameters.AddWithValue("part_count", document.PartCount);
            insert.Parameters.AddWithValue("object_key", document.ObjectKey);
            insert.Parameters.AddWithValue("upload_id", document.UploadId);
            insert.Parameters.AddWithValue("created_at", document.CreatedAt);
            insert.Parameters.AddWithValue("upload_expires_at", document.UploadExpiresAt);
            insert.Parameters.AddWithValue("status", document.Status);
            await insert.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return new KycCreateResult(KycCreateOutcome.Created, document, new KycUsage(usage.Documents + 1, usage.Bytes + document.SizeBytes));
    }

    public Task<bool> AttachUploadAsync(Guid id, string uploadId, CancellationToken ct) =>
        ExecuteAsync(
            "UPDATE kyc_documents SET upload_id = @upload_id WHERE id = @id AND status = 'uploading' AND upload_id = ''",
            ct, ("id", id), ("upload_id", uploadId));

    public Task<bool> MarkUploadedAsync(Guid id, DateTimeOffset at, CancellationToken ct) =>
        ExecuteAsync(
            "UPDATE kyc_documents SET status = 'pending', uploaded_at = @at, lease_until = NULL WHERE id = @id AND status = 'uploading'",
            ct, ("id", id), ("at", at));

    public async Task<KycDocument?> ClaimForScanAsync(DateTimeOffset now, TimeSpan lease, CancellationToken ct)
    {
        await ReadyAsync();
        await using var command = dataSource.CreateCommand($"""
            UPDATE kyc_documents SET status = 'scanning', scan_attempts = scan_attempts + 1, lease_until = @until
            WHERE id = (
                SELECT id FROM kyc_documents
                WHERE status IN ('pending', 'scanning') AND (lease_until IS NULL OR lease_until <= @now)
                ORDER BY uploaded_at
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING {Columns}
            """);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("until", now + lease);
        return await SingleAsync(command, ct);
    }

    public Task<bool> ReleaseAsync(Guid id, int attempt, DateTimeOffset notBefore, CancellationToken ct) =>
        ExecuteAsync(
            "UPDATE kyc_documents SET status = 'pending', lease_until = @not_before WHERE id = @id AND status = 'scanning' AND scan_attempts = @attempt",
            ct, ("id", id), ("attempt", attempt), ("not_before", notBefore));

    public Task<bool> DecideAsync(Guid id, int attempt, string status, string? code, string? message, DateTimeOffset at, CancellationToken ct) =>
        status is not (KycDocumentStatus.Verified or KycDocumentStatus.Rejected)
            ? throw new ArgumentException("A scan decides verified or rejected.", nameof(status))
            : ExecuteAsync(
                "UPDATE kyc_documents SET status = @status, lease_until = NULL, decided_at = @at, rejection_code = @code, rejection_message = @message " +
                "WHERE id = @id AND status = 'scanning' AND scan_attempts = @attempt",
                ct, ("id", id), ("attempt", attempt), ("status", status), ("at", at), ("code", (object?)code ?? DBNull.Value),
                ("message", (object?)message ?? DBNull.Value));

    public async Task<IReadOnlyList<KycDocument>> StaleUploadsAsync(DateTimeOffset now, int limit, CancellationToken ct)
    {
        await ReadyAsync();
        await using var command = dataSource.CreateCommand(
            $"SELECT {Columns} FROM kyc_documents WHERE status = 'uploading' AND upload_expires_at <= @now ORDER BY upload_expires_at LIMIT @limit");
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("limit", limit);
        var documents = new List<KycDocument>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            documents.Add(Read(reader));
        }

        return documents;
    }

    public Task<bool> ExpireAsync(Guid id, DateTimeOffset at, CancellationToken ct) =>
        ExecuteAsync("UPDATE kyc_documents SET status = 'expired', decided_at = @at WHERE id = @id AND status = 'uploading'", ct, ("id", id), ("at", at));

    private async Task<bool> ExecuteAsync(string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await ReadyAsync();
        await using var command = dataSource.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    private static async Task<KycDocument?> SingleAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    private static KycDocument Read(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7),
        r.GetInt64(8), r.GetInt64(9), r.GetInt32(10), r.GetString(11), r.GetString(12), At(r, 13)!.Value, At(r, 14)!.Value, r.GetString(15),
        r.GetInt32(16), At(r, 17), At(r, 18), At(r, 19), r.IsDBNull(20) ? null : r.GetString(20), r.IsDBNull(21) ? null : r.GetString(21));

    private static DateTimeOffset? At(NpgsqlDataReader r, int ordinal) =>
        r.IsDBNull(ordinal) ? null : new DateTimeOffset(r.GetFieldValue<DateTime>(ordinal), TimeSpan.Zero);
}
