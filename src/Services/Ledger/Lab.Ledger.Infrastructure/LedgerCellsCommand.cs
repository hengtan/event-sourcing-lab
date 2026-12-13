using Lab.Tenancy;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// The operator's tool, run from the Ledger binary with the same configuration as the service:
/// <c>cells list</c>, <c>cells checksum TENANT</c>, <c>cells move TENANT CELL</c> and <c>cells abort TENANT</c>.
/// Exit code 0 means done (or nothing to do), 2 means the move was aborted and the tenant stayed where it was, 1 means refused or misused.
/// </summary>
public static class LedgerCellsCommand
{
    public static async Task<int> RunAsync(string[] args, IConfiguration configuration, TextWriter output, CancellationToken ct)
    {
        var topology = LedgerCellTopology.Read(configuration, TenantCatalog.From(configuration));
        if (topology is null)
        {
            await output.WriteLineAsync("Ledger:Cells is not configured: the Ledger runs one journal store and has no cells to move between.");
            return 1;
        }

        await using var control = NpgsqlDataSource.Create(configuration["Postgres:ConnectionString"]!);
        await using var cells = new LedgerCells(topology);
        await PostgresTenantPlacementDirectory.EnsureAsync(control, ct);
        await cells.EnsureAsync(ct);
        var directory = new PostgresTenantPlacementDirectory(control);
        var migration = new TenantCellMigration(cells, directory);

        switch (args)
        {
            case ["list"]:
                var recorded = (await directory.AllAsync(ct)).ToDictionary(p => p.Tenant, StringComparer.OrdinalIgnoreCase);
                foreach (var (tenant, home) in topology.Homes.OrderBy(h => h.Key, StringComparer.Ordinal))
                {
                    var placement = recorded.GetValueOrDefault(tenant);
                    await output.WriteLineAsync($"{tenant}\t{placement?.Cell ?? home}\t{(placement?.State ?? PlacementState.Active).ToString().ToLowerInvariant()}{(placement?.Target is { } t ? $" -> {t}" : string.Empty)}");
                }

                return 0;
            case ["checksum", var tenant]:
                foreach (var cell in topology.Cells.Keys.Order(StringComparer.Ordinal))
                {
                    await output.WriteLineAsync(TenantCellMigration.Describe(cell, await cells[cell].ChecksumAsync(tenant.ToLowerInvariant(), ct)));
                }

                return 0;
            case ["move", var tenant, var cell]:
                return await PrintAsync(await migration.RunAsync(tenant, cell, ct), output);
            case ["abort", var tenant]:
                return await PrintAsync(await migration.AbortAsync(tenant, ct), output);
            default:
                await output.WriteLineAsync("usage: cells list | cells checksum TENANT | cells move TENANT CELL | cells abort TENANT");
                return 1;
        }
    }

    private static async Task<int> PrintAsync(MigrationReport report, TextWriter output)
    {
        foreach (var line in report.Log)
        {
            await output.WriteLineAsync(line);
        }

        var outcome = report.Outcome == MigrationOutcome.AlreadyThere ? "already_there" : report.Outcome.ToString().ToLowerInvariant();
        await output.WriteLineAsync($"outcome: {outcome}{(report.Reason is { } r ? $" ({r})" : string.Empty)}");
        return report.Outcome switch
        {
            MigrationOutcome.Moved or MigrationOutcome.AlreadyThere => 0,
            MigrationOutcome.Aborted => 2,
            _ => 1,
        };
    }
}
