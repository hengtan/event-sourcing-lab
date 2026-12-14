using System.Text.RegularExpressions;
using Lab.Resilience;
using Lab.SharedKernel;
using Lab.Tenancy;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

public static class CellErrors
{
    public const string MigratingCode = "ledger.tenant_migrating";

    public static readonly Error TenantMigrating = Error.Unavailable(MigratingCode,
        "This tenant is moving between cells and its writes are frozen. Nothing was booked, so the same Idempotency-Key can be retried after the time in Retry-After.");

    public static readonly Error TenantMoved = Error.Unavailable("ledger.tenant_moved", "This tenant no longer lives in this cell.");

    public const string SaturatedCode = "ledger.cell_saturated";

    public static readonly Error CellSaturated = Error.Unavailable(SaturatedCode,
        "The tenant's cell has every write slot taken by slower writes. Nothing was booked, so the same Idempotency-Key can be retried after the time in Retry-After.");

    public static readonly Error NoPlacement = Error.Forbidden("ledger.no_placement", "The tenant has no cell placement.");

    public static Error CopyConflict(string detail) => Error.Conflict("ledger.cell_copy_conflict", $"The copy between cells was refused: {detail}.");
}

/// <summary>
/// One cell: its own Postgres database (or schema), with its own connection pool and its own bulkhead of MaxConcurrentWrites, so nothing of
/// one cell waits on another.
/// </summary>
public sealed record CellSettings(string Name, string ConnectionString, string? Schema, int MaxConcurrentWrites)
{
    public const int DefaultMaxConcurrentWrites = 64;

    public string EffectiveConnectionString =>
        Schema is null ? ConnectionString : new NpgsqlConnectionStringBuilder(ConnectionString) { SearchPath = Schema }.ConnectionString;
}

/// <summary>
/// Ledger:Cells:{name}:ConnectionString (and optional Schema) defines the cells, and the catalog's Tenants:{id}:Settings:Cell places a tenant
/// in one of them, the shared cell when unset. Read fails closed: a tenant in a cell that is not defined, a cell without a connection string,
/// a malformed name, or cells without the control database for the placement directory all stop startup with a message that names the fault.
/// </summary>
public sealed partial class LedgerCellTopology
{
    public const string SharedCell = "shared";

    private LedgerCellTopology(IReadOnlyDictionary<string, CellSettings> cells, IReadOnlyDictionary<string, string> homes, TimeSpan placementCache, double placementCacheJitter)
    {
        Cells = cells;
        Homes = homes;
        PlacementCache = placementCache;
        PlacementCacheJitter = placementCacheJitter;
    }

    public IReadOnlyDictionary<string, CellSettings> Cells { get; }

    /// <summary>The cell each catalog tenant starts in.</summary>
    public IReadOnlyDictionary<string, string> Homes { get; }

    public TimeSpan PlacementCache { get; }

    /// <summary>Spread applied to <see cref="PlacementCache"/> on every cached answer (Ledger:Placement:CacheJitter, 0.2 by default).</summary>
    public double PlacementCacheJitter { get; }

    public string? HomeOf(string tenant) => Homes.TryGetValue(tenant, out var cell) ? cell : null;

    public bool Defines(string cell) => Cells.ContainsKey(cell);

    public static LedgerCellTopology? Read(IConfiguration configuration, TenantCatalog catalog)
    {
        var section = configuration.GetSection("Ledger:Cells");
        var placed = catalog.Ids.Select(id => (Id: id, Cell: catalog.Find(id)!.Cell)).ToList();
        if (!section.GetChildren().Any())
        {
            if (placed.FirstOrDefault(p => p.Cell is not null && p.Cell != SharedCell) is { Id: not null } stray)
            {
                throw new InvalidOperationException(
                    $"Tenant '{stray.Id}' is placed in cell '{stray.Cell}', but Ledger:Cells defines no cell. Define Ledger:Cells:{stray.Cell}:ConnectionString or remove the placement.");
            }

            return null;
        }

        if (string.IsNullOrWhiteSpace(configuration["Postgres:ConnectionString"]))
        {
            throw new InvalidOperationException("Ledger:Cells needs Postgres:ConnectionString: the control database keeps the placement directory every replica reads.");
        }

        var cells = new Dictionary<string, CellSettings>(StringComparer.Ordinal);
        foreach (var child in section.GetChildren())
        {
            var name = child.Key.ToLowerInvariant();
            if (!CellName().IsMatch(name))
            {
                throw new InvalidOperationException($"Ledger:Cells:{child.Key} is not a valid cell name: use lower case letters, digits and dashes.");
            }

            var connection = child["ConnectionString"];
            if (string.IsNullOrWhiteSpace(connection))
            {
                throw new InvalidOperationException($"Ledger:Cells:{child.Key}:ConnectionString is required: a cell is its own journal store.");
            }

            var schema = child["Schema"];
            if (schema is not null && !SchemaName().IsMatch(schema))
            {
                throw new InvalidOperationException($"Ledger:Cells:{child.Key}:Schema '{schema}' is not a valid schema name.");
            }

            var slots = child.GetValue("MaxConcurrentWrites", CellSettings.DefaultMaxConcurrentWrites);
            if (slots < 1)
            {
                throw new InvalidOperationException($"Ledger:Cells:{child.Key}:MaxConcurrentWrites must be at least 1.");
            }

            cells[name] = new CellSettings(name, connection, string.IsNullOrWhiteSpace(schema) ? null : schema, slots);
        }

        var duplicate = cells.Values.GroupBy(c => c.EffectiveConnectionString).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new InvalidOperationException(
                $"Cells {string.Join(" and ", duplicate.Select(c => c.Name))} point at the same database and schema, so they would not be isolated.");
        }

        var homes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, cell) in placed)
        {
            var home = cell ?? SharedCell;
            if (!cells.ContainsKey(home))
            {
                throw new InvalidOperationException($"Tenant '{id}' is placed in cell '{home}', which Ledger:Cells does not define.");
            }

            homes[id] = home;
        }

        var seconds = configuration.GetValue("Ledger:Placement:CacheSeconds", 2.0);
        var jitter = configuration.GetValue("Ledger:Placement:CacheJitter", TtlJitter.DefaultSpread);
        if (!(jitter >= 0 && jitter < 1))
        {
            throw new InvalidOperationException($"Ledger:Placement:CacheJitter must be at least 0 and less than 1; it is {jitter}.");
        }

        return new LedgerCellTopology(cells, homes, TimeSpan.FromSeconds(Math.Max(0, seconds)), jitter);
    }

    /// <summary>A placement recorded by an earlier migration must still point at defined cells, or the service refuses to start.</summary>
    public void Validate(IEnumerable<TenantPlacement> recorded)
    {
        foreach (var placement in recorded)
        {
            if (!Defines(placement.Cell))
            {
                throw new InvalidOperationException(
                    $"The placement directory puts tenant '{placement.Tenant}' in cell '{placement.Cell}', which Ledger:Cells does not define.");
            }

            if (placement.Target is { } target && !Defines(target))
            {
                throw new InvalidOperationException(
                    $"The placement directory is moving tenant '{placement.Tenant}' to cell '{target}', which Ledger:Cells does not define.");
            }
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$")]
    private static partial Regex CellName();

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex SchemaName();
}

/// <summary>The journal store of every cell, each on its own data source. Disposing it closes every pool.</summary>
public sealed class LedgerCells : IAsyncDisposable
{
    private readonly Dictionary<string, NpgsqlDataSource> _sources = new(StringComparer.Ordinal);

    public LedgerCells(LedgerCellTopology topology)
    {
        Topology = topology;
        foreach (var cell in topology.Cells.Values)
        {
            var source = NpgsqlDataSource.Create(cell.EffectiveConnectionString);
            _sources[cell.Name] = source;
            Stores[cell.Name] = new PostgresJournalStore(source);
        }
    }

    public LedgerCellTopology Topology { get; }

    public Dictionary<string, PostgresJournalStore> Stores { get; } = new(StringComparer.Ordinal);

    public PostgresJournalStore this[string cell] =>
        Stores.TryGetValue(cell, out var store) ? store : throw new InvalidOperationException($"Cell '{cell}' is not defined in Ledger:Cells.");

    public async Task EnsureAsync(CancellationToken ct)
    {
        foreach (var cell in Topology.Cells.Values)
        {
            var source = _sources[cell.Name];
            if (cell.Schema is { } schema)
            {
                await using var create = source.CreateCommand($"CREATE SCHEMA IF NOT EXISTS \"{schema}\"");
                await create.ExecuteNonQueryAsync(ct);
            }

            await PostgresJournalStore.EnsureAsync(source, ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var source in _sources.Values)
        {
            await source.DisposeAsync();
        }
    }
}
