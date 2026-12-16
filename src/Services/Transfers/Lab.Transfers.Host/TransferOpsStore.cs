using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lab.Sagas;
using Lab.Sagas.Postgres;
using Lab.SharedKernel;
using Lab.Transfers.Application;
using Lab.Transfers.Contracts;
using Npgsql;
using NpgsqlTypes;

namespace Lab.Transfers.Host;

public enum StaffActionKind
{
    Resume,
    Compensate,
}

/// <summary>One staff request to release a parked transfer. The key is scoped to the tenant and the person, like every other Idempotency-Key.</summary>
public sealed record StaffActionRequest(string TenantId, string Actor, string IdempotencyKey, Guid TransferId, StaffActionKind Kind, string Reason)
{
    public string Action => Kind == StaffActionKind.Resume ? "resumed" : "compensation_forced";

    public string Hash() =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Kind}\n{TransferId:N}\n{Reason}")));
}

/// <summary>What a staff request answered: the status, the body of a success or the error of a refusal, and whether this is a replay of an earlier answer.</summary>
public sealed record StaffActionAnswer(int Status, TransferStaffActionResponse? Accepted, Error? Refused, bool Replayed);

public sealed record StaffActionRecord(
    string Action, string Actor, string Reason, DateTimeOffset At, int Status, string? ErrorCode, string IdempotencyKey);

/// <summary>
/// The attention queue of parked transfers and the audit trail of what staff did about them, in the Transfers database next to the sagas, so a
/// change to a saga and the record of who asked for it commit in one transaction. Items are documents with the columns a list needs beside
/// them; the version is the compare-and-set, as in the Ledger's ops queue.
/// </summary>
public sealed class TransferOpsStore(NpgsqlDataSource dataSource, TimeProvider time)
{
    public const string Ddl = """
        CREATE TABLE IF NOT EXISTS transfer_attention_items (
            transfer_id uuid PRIMARY KEY,
            tenant_id text NOT NULL,
            status int NOT NULL,
            due_at timestamptz NOT NULL,
            version int NOT NULL,
            body jsonb NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_transfer_attention_items_tenant ON transfer_attention_items (tenant_id, status, due_at);
        CREATE TABLE IF NOT EXISTS transfer_staff_actions (
            tenant_id text NOT NULL,
            actor text NOT NULL,
            idempotency_key text NOT NULL,
            transfer_id uuid NOT NULL,
            action text NOT NULL,
            reason text NOT NULL,
            request_hash text NOT NULL,
            status int NOT NULL,
            error_code text NULL,
            error_message text NULL,
            response text NULL,
            at timestamptz NOT NULL,
            PRIMARY KEY (tenant_id, actor, idempotency_key));
        CREATE INDEX IF NOT EXISTS ix_transfer_staff_actions_transfer ON transfer_staff_actions (transfer_id, at);
        """;

    private const string ItemColumns = "transfer_id, tenant_id, status, due_at, version, body";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static readonly Error KeyReuse = Error.BusinessRule("idempotency.key_reuse", "This Idempotency-Key was already used with a different request.");

    public async Task<AttentionItem?> GetAsync(Guid transferId, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT body FROM transfer_attention_items WHERE transfer_id = $1");
        command.Parameters.AddWithValue(transferId);
        return await command.ExecuteScalarAsync(ct) is string body ? Deserialize(body) : null;
    }

    public async Task<IReadOnlyList<AttentionItem>> ListAsync(string tenantId, AttentionStatus? status, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT body FROM transfer_attention_items WHERE tenant_id = $1 AND ($2::int IS NULL OR status = $2) ORDER BY due_at, transfer_id LIMIT 500");
        command.Parameters.AddWithValue(tenantId);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = status is null ? DBNull.Value : (int)status });
        return await ReadItemsAsync(command, ct);
    }

    /// <summary>Every item not yet resolved, in every tenant, for the monitor that closes them.</summary>
    public async Task<IReadOnlyList<AttentionItem>> ListUnresolvedAsync(int limit, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT body FROM transfer_attention_items WHERE status <> $1 ORDER BY due_at, transfer_id LIMIT $2");
        command.Parameters.AddWithValue((int)AttentionStatus.Resolved);
        command.Parameters.AddWithValue(limit);
        return await ReadItemsAsync(command, ct);
    }

    public async Task<bool> TryInsertAsync(AttentionItem item, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            $"INSERT INTO transfer_attention_items ({ItemColumns}) VALUES ($1, $2, $3, $4, $5, $6::jsonb) ON CONFLICT (transfer_id) DO NOTHING");
        Bind(command, item);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<bool> TryReplaceAsync(AttentionItem item, int expectedVersion, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "UPDATE transfer_attention_items SET status = $3, due_at = $4, version = $5, body = $6::jsonb WHERE transfer_id = $1 AND tenant_id = $2 AND version = $7");
        Bind(command, item);
        command.Parameters.AddWithValue(expectedVersion);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<IReadOnlyList<StaffActionRecord>> ListActionsAsync(string tenantId, Guid transferId, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT action, actor, reason, at, status, error_code, idempotency_key FROM transfer_staff_actions WHERE tenant_id = $1 AND transfer_id = $2 ORDER BY at, idempotency_key");
        command.Parameters.AddWithValue(tenantId);
        command.Parameters.AddWithValue(transferId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var found = new List<StaffActionRecord>();
        while (await reader.ReadAsync(ct))
        {
            found.Add(new StaffActionRecord(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3), reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6)));
        }

        return found;
    }

    /// <summary>
    /// Resumes or compensates a parked transfer in one transaction: the Idempotency-Key is locked, an earlier answer under it is replayed (or
    /// refused when the request differs), the saga row is locked, the plan is saved, the attention item records who acted and why, and the
    /// request is written to the audit trail with its answer. Refusals are recorded too, so a retry gets the same refusal. A runner then drives
    /// the saga from where it stopped.
    /// </summary>
    public async Task<StaffActionAnswer> ActAsync(StaffActionRequest request, SagaOrchestrator<TransferContext> orchestrator, CancellationToken ct)
    {
        var hash = request.Hash();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var lockKey = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction))
        {
            lockKey.Parameters.AddWithValue($"transfer-staff/{request.TenantId}/{request.Actor}/{request.IdempotencyKey}");
            await lockKey.ExecuteNonQueryAsync(ct);
        }

        if (await FindAnswerAsync(connection, transaction, request, ct) is { } earlier)
        {
            await transaction.RollbackAsync(ct);
            return earlier.Hash == hash ? earlier.Answer with { Replayed = true } : new StaffActionAnswer(422, null, KeyReuse, false);
        }

        var now = time.GetUtcNow();
        var answer = await DecideAsync(connection, transaction, request, orchestrator, now, ct);
        await using (var record = new NpgsqlCommand(
            "INSERT INTO transfer_staff_actions (tenant_id, actor, idempotency_key, transfer_id, action, reason, request_hash, status, error_code, error_message, response, at) " +
            "VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)", connection, transaction))
        {
            record.Parameters.AddWithValue(request.TenantId);
            record.Parameters.AddWithValue(request.Actor);
            record.Parameters.AddWithValue(request.IdempotencyKey);
            record.Parameters.AddWithValue(request.TransferId);
            record.Parameters.AddWithValue(request.Action);
            record.Parameters.AddWithValue(request.Reason);
            record.Parameters.AddWithValue(hash);
            record.Parameters.AddWithValue(answer.Status);
            record.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)answer.Refused?.Code ?? DBNull.Value });
            record.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)answer.Refused?.Message ?? DBNull.Value });
            record.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.Text,
                Value = answer.Accepted is null ? DBNull.Value : JsonSerializer.Serialize(answer.Accepted, Json),
            });
            record.Parameters.AddWithValue(now);
            await record.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return answer;
    }

    private static async Task<StaffActionAnswer> DecideAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, StaffActionRequest request, SagaOrchestrator<TransferContext> orchestrator,
        DateTimeOffset now, CancellationToken ct)
    {
        var saga = await PostgresSagaStateStore.LoadForUpdateAsync(connection, transaction, request.TransferId, ct);
        if (saga is null || TransferContexts.Read(saga) is not { } context || TransferContexts.NormalizeTenant(context.TenantId) != request.TenantId)
        {
            return new StaffActionAnswer(404, null, AttentionErrors.TransferNotFound, false);
        }

        var parked = ParkedTransfer.Describe(orchestrator.Definition, saga);
        var planned = request.Kind == StaffActionKind.Resume ? orchestrator.PlanResume(saga) : orchestrator.PlanCompensation(saga);
        if (planned.IsFailure || parked is null)
        {
            return new StaffActionAnswer(409, null, planned.IsFailure ? planned.Error : SagaErrors.NotParked, false);
        }

        var released = await PostgresSagaStateStore.SaveAsync(connection, transaction, planned.Value, ct);
        var current = await LoadItemForUpdateAsync(connection, transaction, saga.Id, ct);
        var item = (current is null ? AttentionItem.Open(parked, now) : current.IsBehind(parked) ? current.ParkedAgain(parked, now) : current)
            .Acted(request.Action, request.Actor, request.Reason, now);
        await using (var upsert = new NpgsqlCommand(
            $"INSERT INTO transfer_attention_items ({ItemColumns}) VALUES ($1, $2, $3, $4, $5, $6::jsonb) " +
            "ON CONFLICT (transfer_id) DO UPDATE SET status = excluded.status, due_at = excluded.due_at, version = excluded.version, body = excluded.body",
            connection, transaction))
        {
            Bind(upsert, item);
            await upsert.ExecuteNonQueryAsync(ct);
        }

        return new StaffActionAnswer(
            202, new TransferStaffActionResponse(
                saga.Id, request.Action, request.Actor, request.Reason, now, released.Status.ToString(), Map(item, released.Status, now)), null, false);
    }

    public static TransferAttentionResponse Map(AttentionItem i, SagaStatus transferStatus, DateTimeOffset now) =>
        new(i.TransferId, i.TenantId, i.Step, i.Compensating, i.Reason, i.MoneyAtRisk, i.AmountAtRiskMinor, i.Currency, i.OpenedAt, i.DueAt, i.Owner,
            i.Status.ToString(), i.Resolution, i.ResolvedAt, i.IsOverdue(now), transferStatus.ToString(), i.Version,
            [.. i.History.Select(h => new TransferAttentionHistoryResponse(h.At, h.Actor, h.Action, h.Note))]);

    private sealed record EarlierAnswer(string Hash, StaffActionAnswer Answer);

    private static async Task<EarlierAnswer?> FindAnswerAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, StaffActionRequest request, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT request_hash, status, error_code, error_message, response FROM transfer_staff_actions WHERE tenant_id = $1 AND actor = $2 AND idempotency_key = $3",
            connection, transaction);
        command.Parameters.AddWithValue(request.TenantId);
        command.Parameters.AddWithValue(request.Actor);
        command.Parameters.AddWithValue(request.IdempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        var status = reader.GetInt32(1);
        var accepted = reader.IsDBNull(4) ? null : JsonSerializer.Deserialize<TransferStaffActionResponse>(reader.GetString(4), Json);
        var refused = reader.IsDBNull(2) ? null : new Error(reader.GetString(2), reader.IsDBNull(3) ? string.Empty : reader.GetString(3));
        return new EarlierAnswer(reader.GetString(0), new StaffActionAnswer(status, accepted, refused, false));
    }

    private static async Task<AttentionItem?> LoadItemForUpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid transferId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT body FROM transfer_attention_items WHERE transfer_id = $1 FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue(transferId);
        return await command.ExecuteScalarAsync(ct) is string body ? Deserialize(body) : null;
    }

    private static async Task<IReadOnlyList<AttentionItem>> ReadItemsAsync(NpgsqlCommand command, CancellationToken ct)
    {
        var items = new List<AttentionItem>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(Deserialize(reader.GetString(0)));
        }

        return items;
    }

    private static AttentionItem Deserialize(string body) => JsonSerializer.Deserialize<AttentionItem>(body, Json)!;

    private static void Bind(NpgsqlCommand command, AttentionItem item)
    {
        command.Parameters.AddWithValue(item.TransferId);
        command.Parameters.AddWithValue(item.TenantId);
        command.Parameters.AddWithValue((int)item.Status);
        command.Parameters.AddWithValue(item.DueAt);
        command.Parameters.AddWithValue(item.Version);
        command.Parameters.AddWithValue(NpgsqlDbType.Text, JsonSerializer.Serialize(item, Json));
    }
}
