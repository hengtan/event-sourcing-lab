using System.Text.Json;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// The ops queue in Postgres. The item is a document, with the columns a list needs next to it; the version is the compare-and-set.
/// Every call runs for one tenant (see <see cref="LedgerTenantSession"/>), so row level security keeps another tenant's items out of it.
/// </summary>
public sealed class PostgresOpsStore(NpgsqlDataSource dataSource) : IOpsStore
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS ledger_ops_items (
            id uuid PRIMARY KEY,
            tenant_id text NOT NULL,
            status int NOT NULL,
            due_at timestamptz NOT NULL,
            version int NOT NULL,
            body jsonb NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_ledger_ops_items_tenant ON ledger_ops_items (tenant_id, status, due_at);
        """;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public static async Task EnsureAsync(NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(ct);
    }

    public Task<OpsItem?> GetAsync(string tenantId, Guid id, CancellationToken ct) =>
        LedgerTenantSession.RunAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand("SELECT body FROM ledger_ops_items WHERE id = $1 AND tenant_id = $2", connection, transaction);
            command.Parameters.AddWithValue(id);
            command.Parameters.AddWithValue(tenantId);
            return await command.ExecuteScalarAsync(ct) is string body ? JsonSerializer.Deserialize<OpsItem>(body, Json) : null;
        }, ct);

    public Task<IReadOnlyList<OpsItem>> ListAsync(string tenantId, OpsStatus? status, CancellationToken ct) =>
        LedgerTenantSession.RunAsync<IReadOnlyList<OpsItem>>(dataSource, tenantId, async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand(
                "SELECT body FROM ledger_ops_items WHERE tenant_id = $1 AND ($2::int IS NULL OR status = $2) ORDER BY due_at, (body->>'subject') COLLATE \"C\"", connection, transaction);
            command.Parameters.AddWithValue(tenantId);
            command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Integer, Value = status is null ? DBNull.Value : (int)status });
            var items = new List<OpsItem>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                items.Add(JsonSerializer.Deserialize<OpsItem>(reader.GetString(0), Json)!);
            }

            return items;
        }, ct);

    public Task<bool> TryInsertAsync(OpsItem item, CancellationToken ct) =>
        LedgerTenantSession.RunAsync(dataSource, item.TenantId, async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand(
                "INSERT INTO ledger_ops_items (id, tenant_id, status, due_at, version, body) VALUES ($1, $2, $3, $4, $5, $6::jsonb) ON CONFLICT (id) DO NOTHING", connection, transaction);
            Bind(command, item);
            return await command.ExecuteNonQueryAsync(ct) == 1;
        }, ct);

    public Task<bool> TryReplaceAsync(OpsItem item, int expectedVersion, CancellationToken ct) =>
        LedgerTenantSession.RunAsync(dataSource, item.TenantId, async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand(
                "UPDATE ledger_ops_items SET status = $3, due_at = $4, version = $5, body = $6::jsonb WHERE id = $1 AND tenant_id = $2 AND version = $7", connection, transaction);
            Bind(command, item);
            command.Parameters.AddWithValue(expectedVersion);
            return await command.ExecuteNonQueryAsync(ct) == 1;
        }, ct);

    private static void Bind(NpgsqlCommand command, OpsItem item)
    {
        command.Parameters.AddWithValue(item.Id);
        command.Parameters.AddWithValue(item.TenantId);
        command.Parameters.AddWithValue((int)item.Status);
        command.Parameters.AddWithValue(item.DueAt);
        command.Parameters.AddWithValue(item.Version);
        command.Parameters.AddWithValue(NpgsqlDbType.Text, JsonSerializer.Serialize(item, Json));
    }
}
