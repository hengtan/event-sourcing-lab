using System.Collections.Concurrent;
using Lab.Resilience;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

public enum PlacementState
{
    Active,
    Migrating,
}

/// <summary>Where a tenant's journals live now. Target is set only while a migration is moving it there.</summary>
public sealed record TenantPlacement(string Tenant, string Cell, PlacementState State, string? Target);

/// <summary>
/// The placements migrations recorded, kept where every replica reads them. A tenant with no record is in the cell the catalog gives it.
/// Every change is a compare and set on the current cell, and is also appended to a history that is never edited.
/// </summary>
public interface ITenantPlacementDirectory
{
    Task<TenantPlacement?> FindAsync(string tenant, CancellationToken ct);

    Task<IReadOnlyList<TenantPlacement>> AllAsync(CancellationToken ct);

    /// <summary>Marks the tenant as migrating from one cell to another. False when the tenant is not in <paramref name="from"/> any more.</summary>
    Task<bool> BeginMoveAsync(string tenant, string from, string to, CancellationToken ct);

    /// <summary>Puts the tenant in <paramref name="to"/>, active. False unless the tenant was migrating from <paramref name="from"/> to it.</summary>
    Task<bool> CompleteMoveAsync(string tenant, string from, string to, CancellationToken ct);

    /// <summary>Leaves the tenant in <paramref name="from"/>, active.</summary>
    Task AbortMoveAsync(string tenant, string from, CancellationToken ct);
}

public sealed class PostgresTenantPlacementDirectory(NpgsqlDataSource control) : ITenantPlacementDirectory
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS ledger_placements (
            tenant_id text PRIMARY KEY,
            cell text NOT NULL,
            state text NOT NULL CHECK (state IN ('active', 'migrating')),
            target text,
            updated_at timestamptz NOT NULL DEFAULT now());
        CREATE TABLE IF NOT EXISTS ledger_placement_history (
            seq bigserial PRIMARY KEY,
            tenant_id text NOT NULL,
            step text NOT NULL,
            from_cell text NOT NULL,
            to_cell text,
            at timestamptz NOT NULL DEFAULT now());
        """;

    public static async Task EnsureAsync(NpgsqlDataSource control, CancellationToken ct)
    {
        await using var command = control.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<TenantPlacement?> FindAsync(string tenant, CancellationToken ct)
    {
        await using var command = control.CreateCommand("SELECT tenant_id, cell, state, target FROM ledger_placements WHERE tenant_id = @t");
        command.Parameters.AddWithValue("t", tenant.ToLowerInvariant());
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    public async Task<IReadOnlyList<TenantPlacement>> AllAsync(CancellationToken ct)
    {
        await using var command = control.CreateCommand("SELECT tenant_id, cell, state, target FROM ledger_placements ORDER BY tenant_id");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var all = new List<TenantPlacement>();
        while (await reader.ReadAsync(ct))
        {
            all.Add(Read(reader));
        }

        return all;
    }

    public Task<bool> BeginMoveAsync(string tenant, string from, string to, CancellationToken ct) =>
        ChangeAsync(tenant, "begin", from, to,
            """
            INSERT INTO ledger_placements AS p (tenant_id, cell, state, target) VALUES (@t, @from, 'migrating', @to)
            ON CONFLICT (tenant_id) DO UPDATE SET state = 'migrating', target = @to, updated_at = now()
            WHERE p.cell = @from AND (p.state = 'active' OR p.target = @to)
            """, ct);

    public Task<bool> CompleteMoveAsync(string tenant, string from, string to, CancellationToken ct) =>
        ChangeAsync(tenant, "complete", from, to,
            "UPDATE ledger_placements SET cell = @to, state = 'active', target = NULL, updated_at = now() WHERE tenant_id = @t AND cell = @from AND state = 'migrating' AND target = @to",
            ct);

    public Task AbortMoveAsync(string tenant, string from, CancellationToken ct) =>
        ChangeAsync(tenant, "abort", from, null,
            "UPDATE ledger_placements SET state = 'active', target = NULL, updated_at = now() WHERE tenant_id = @t AND cell = @from",
            ct);

    private async Task<bool> ChangeAsync(string tenant, string step, string from, string? to, string sql, CancellationToken ct)
    {
        await using var connection = await control.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var change = new NpgsqlCommand(sql, connection, transaction))
        {
            change.Parameters.AddWithValue("t", tenant.ToLowerInvariant());
            change.Parameters.AddWithValue("from", from);
            change.Parameters.AddWithValue("to", (object?)to ?? DBNull.Value);
            if (await change.ExecuteNonQueryAsync(ct) == 0)
            {
                await transaction.RollbackAsync(ct);
                return false;
            }
        }

        await using (var history = new NpgsqlCommand("INSERT INTO ledger_placement_history (tenant_id, step, from_cell, to_cell) VALUES (@t, @s, @from, @to)", connection, transaction))
        {
            history.Parameters.AddWithValue("t", tenant.ToLowerInvariant());
            history.Parameters.AddWithValue("s", step);
            history.Parameters.AddWithValue("from", from);
            history.Parameters.AddWithValue("to", (object?)to ?? DBNull.Value);
            await history.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return true;
    }

    private static TenantPlacement Read(NpgsqlDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1), reader.GetString(2) == "migrating" ? PlacementState.Migrating : PlacementState.Active, reader.IsDBNull(3) ? null : reader.GetString(3));
}

/// <summary>Where a tenant's journals are read and written right now, as the cell router asks for it on every call.</summary>
public interface ITenantCellResolver
{
    Task<TenantPlacement?> ResolveAsync(string tenant, CancellationToken ct);

    /// <summary>Drops any cached answer for the tenant, so the next call asks the directory again.</summary>
    void Forget(string tenant);
}

/// <summary>
/// Resolves a tenant's cell: the recorded placement if a migration left one, otherwise the catalog's. Answers are cached for
/// Ledger:Placement:CacheSeconds, spread by Ledger:Placement:CacheJitter. Concurrent misses for the same tenant in one process share a single
/// directory read. A stale answer cannot misplace money: the fence in the old cell refuses the write, and the router then asks again.
/// If the directory cannot answer, the last known placement is used; with none known the call fails.
/// </summary>
public sealed class TenantPlacements(ITenantPlacementDirectory directory, LedgerCellTopology topology, TimeProvider time) : ITenantCellResolver
{
    private readonly ConcurrentDictionary<string, (TenantPlacement Placement, DateTimeOffset Until)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SingleFlight<string, TenantPlacement> _flights = new(StringComparer.OrdinalIgnoreCase);

    public async Task<TenantPlacement?> ResolveAsync(string tenant, CancellationToken ct)
    {
        if (_cache.TryGetValue(tenant, out var hit) && hit.Until > time.GetUtcNow())
        {
            return hit.Placement;
        }

        if (topology.HomeOf(tenant) is not { } home)
        {
            return null;
        }

        return await _flights.RunAsync(tenant, token => LoadAsync(tenant, home, token), ct);
    }

    private async Task<TenantPlacement> LoadAsync(string tenant, string home, CancellationToken ct)
    {
        _cache.TryGetValue(tenant, out var last);
        TenantPlacement? recorded;
        try
        {
            recorded = await directory.FindAsync(tenant, ct);
        }
        catch (Exception) when (last.Placement is not null)
        {
            return last.Placement;
        }

        var placement = recorded ?? new TenantPlacement(tenant.ToLowerInvariant(), home, PlacementState.Active, null);
        _cache[tenant] = (placement, time.GetUtcNow() + TtlJitter.Apply(topology.PlacementCache, topology.PlacementCacheJitter));
        return placement;
    }

    public void Forget(string tenant) => _cache.TryRemove(tenant, out _);
}
