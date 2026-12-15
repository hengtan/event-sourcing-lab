using System.Collections.Concurrent;
using Lab.Tenancy;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

public enum ShardEntryState
{
    Active,
    Copying,
    Frozen,
}

/// <summary>
/// An override of the hash ring for one tenant. Active pins the tenant to <see cref="Shard"/> (a whale on its dedicated shard, or a tenant
/// kept where it is while the ring changes). Copying and Frozen are the two phases of an online move to <see cref="Target"/>: while copying,
/// reads and writes still go to <see cref="Shard"/>; while frozen, writes are refused and reads still go to <see cref="Shard"/>.
/// Every change bumps <see cref="Version"/>, and a change is accepted only from the version the writer read.
/// </summary>
public sealed record ShardEntry(string Tenant, string Shard, ShardEntryState State, string? Target, long Version);

public interface ITenantShardDirectory
{
    Task<ShardEntry?> FindAsync(string tenant, CancellationToken ct);

    Task<IReadOnlyList<ShardEntry>> AllAsync(CancellationToken ct);

    /// <summary>
    /// Writes the tenant's entry only if its current version is <paramref name="expectedVersion"/> (0 when the tenant has no entry yet), and
    /// returns the new entry, or null when someone else changed it first. Each accepted change is also appended to a history that is never edited.
    /// </summary>
    Task<ShardEntry?> CompareAndSetAsync(string tenant, long expectedVersion, string shard, ShardEntryState state, string? target, string step, CancellationToken ct);
}

public sealed class PostgresTenantShardDirectory(NpgsqlDataSource control) : ITenantShardDirectory
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS ledger_shard_directory (
            tenant_id text PRIMARY KEY,
            shard text NOT NULL,
            state text NOT NULL CHECK (state IN ('active', 'copying', 'frozen')),
            target text,
            version bigint NOT NULL CHECK (version > 0),
            updated_at timestamptz NOT NULL DEFAULT now(),
            CHECK ((state = 'active') = (target IS NULL)));
        CREATE TABLE IF NOT EXISTS ledger_shard_directory_history (
            seq bigserial PRIMARY KEY,
            tenant_id text NOT NULL,
            step text NOT NULL,
            shard text NOT NULL,
            state text NOT NULL,
            target text,
            version bigint NOT NULL,
            at timestamptz NOT NULL DEFAULT now());
        """;

    public static async Task EnsureAsync(NpgsqlDataSource control, CancellationToken ct)
    {
        await using var command = control.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<ShardEntry?> FindAsync(string tenant, CancellationToken ct)
    {
        await using var command = control.CreateCommand("SELECT tenant_id, shard, state, target, version FROM ledger_shard_directory WHERE tenant_id = @t");
        command.Parameters.AddWithValue("t", tenant.ToLowerInvariant());
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    public async Task<IReadOnlyList<ShardEntry>> AllAsync(CancellationToken ct)
    {
        await using var command = control.CreateCommand("SELECT tenant_id, shard, state, target, version FROM ledger_shard_directory ORDER BY tenant_id");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var all = new List<ShardEntry>();
        while (await reader.ReadAsync(ct))
        {
            all.Add(Read(reader));
        }

        return all;
    }

    public async Task<ShardEntry?> CompareAndSetAsync(
        string tenant, long expectedVersion, string shard, ShardEntryState state, string? target, string step, CancellationToken ct)
    {
        tenant = tenant.ToLowerInvariant();
        var next = new ShardEntry(tenant, shard, state, target, expectedVersion + 1);
        await using var connection = await control.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var sql = expectedVersion == 0
            ? "INSERT INTO ledger_shard_directory (tenant_id, shard, state, target, version) VALUES (@t, @s, @st, @tg, @v) ON CONFLICT (tenant_id) DO NOTHING"
            : "UPDATE ledger_shard_directory SET shard = @s, state = @st, target = @tg, version = @v, updated_at = now() WHERE tenant_id = @t AND version = @expected";
        await using (var change = new NpgsqlCommand(sql, connection, transaction))
        {
            Bind(change, next);
            change.Parameters.AddWithValue("expected", expectedVersion);
            if (await change.ExecuteNonQueryAsync(ct) == 0)
            {
                await transaction.RollbackAsync(ct);
                return null;
            }
        }

        await using (var history = new NpgsqlCommand(
            "INSERT INTO ledger_shard_directory_history (tenant_id, step, shard, state, target, version) VALUES (@t, @step, @s, @st, @tg, @v)", connection, transaction))
        {
            Bind(history, next);
            history.Parameters.AddWithValue("step", step);
            await history.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return next;
    }

    private static void Bind(NpgsqlCommand command, ShardEntry entry)
    {
        command.Parameters.AddWithValue("t", entry.Tenant);
        command.Parameters.AddWithValue("s", entry.Shard);
        command.Parameters.AddWithValue("st", entry.State.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("tg", (object?)entry.Target ?? DBNull.Value);
        command.Parameters.AddWithValue("v", entry.Version);
    }

    private static ShardEntry Read(NpgsqlDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1), Enum.Parse<ShardEntryState>(reader.GetString(2), ignoreCase: true),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4));
}

public sealed class InMemoryTenantShardDirectory : ITenantShardDirectory
{
    private readonly ConcurrentDictionary<string, ShardEntry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public List<(string Step, ShardEntry Entry)> History { get; } = [];

    public Task<ShardEntry?> FindAsync(string tenant, CancellationToken ct) =>
        Task.FromResult(_entries.TryGetValue(tenant.ToLowerInvariant(), out var entry) ? entry : null);

    public Task<IReadOnlyList<ShardEntry>> AllAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ShardEntry>>(_entries.Values.OrderBy(e => e.Tenant, StringComparer.Ordinal).ToList());

    public Task<ShardEntry?> CompareAndSetAsync(
        string tenant, long expectedVersion, string shard, ShardEntryState state, string? target, string step, CancellationToken ct)
    {
        tenant = tenant.ToLowerInvariant();
        lock (_gate)
        {
            var current = _entries.TryGetValue(tenant, out var entry) ? entry.Version : 0;
            if (current != expectedVersion)
            {
                return Task.FromResult<ShardEntry?>(null);
            }

            var next = new ShardEntry(tenant, shard, state, state == ShardEntryState.Active ? null : target, expectedVersion + 1);
            _entries[tenant] = next;
            History.Add((step, next));
            return Task.FromResult<ShardEntry?>(next);
        }
    }
}

/// <summary>
/// Maps a tenant to its shard: the directory's override when there is one, otherwise the hash ring. It reads the directory on every call and
/// caches nothing, so a read never lands on a shard the tenant has already left. A tenant whose entry is frozen comes back as migrating,
/// which the cell router turns into a refused write; one being copied stays active on its source shard, so it keeps writing during the copy.
/// </summary>
public sealed class TenantShardRouter : ITenantCellResolver
{
    private readonly ConsistentHashRing _ring;
    private readonly ITenantShardDirectory _directory;
    private readonly HashSet<string> _shards;

    public TenantShardRouter(ConsistentHashRing ring, ITenantShardDirectory directory, IEnumerable<string> shards)
    {
        _ring = ring;
        _directory = directory;
        _shards = shards.ToHashSet(StringComparer.Ordinal);
        if (ring.Shards.FirstOrDefault(s => !_shards.Contains(s)) is { } missing)
        {
            throw new InvalidOperationException($"Shard '{missing}' is on the ring but has no store.");
        }
    }

    public ConsistentHashRing Ring => _ring;

    public async Task<TenantPlacement?> ResolveAsync(string tenant, CancellationToken ct)
    {
        tenant = tenant.ToLowerInvariant();
        var entry = await _directory.FindAsync(tenant, ct);
        if (entry is null)
        {
            return new TenantPlacement(tenant, _ring.ShardFor(tenant), PlacementState.Active, null);
        }

        if (!_shards.Contains(entry.Shard))
        {
            throw new InvalidOperationException($"The shard directory puts tenant '{tenant}' on shard '{entry.Shard}', which has no store.");
        }

        return entry.State == ShardEntryState.Frozen
            ? new TenantPlacement(tenant, entry.Shard, PlacementState.Migrating, entry.Target)
            : new TenantPlacement(tenant, entry.Shard, PlacementState.Active, null);
    }

    public void Forget(string tenant)
    {
    }

    /// <summary>
    /// The tenants, among <paramref name="tenants"/>, that a new ring would place elsewhere and that have no override. Before the new ring goes
    /// live each of them is pinned to its current shard, and then moved online one at a time.
    /// </summary>
    public static IReadOnlyList<(string Tenant, string From, string To)> Rebalance(
        ConsistentHashRing current, ConsistentHashRing next, IEnumerable<string> tenants, IEnumerable<ShardEntry> overrides)
    {
        var pinned = overrides.Select(o => o.Tenant).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return tenants
            .Where(t => !pinned.Contains(t))
            .Select(t => (Tenant: t.ToLowerInvariant(), From: current.ShardFor(t), To: next.ShardFor(t)))
            .Where(m => m.From != m.To)
            .ToList();
    }
}
