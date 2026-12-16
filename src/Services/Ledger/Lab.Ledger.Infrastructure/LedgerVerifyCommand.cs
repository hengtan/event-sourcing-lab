using System.Globalization;
using Lab.Ledger.Application;
using Lab.Tenancy;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// <c>verify</c>, run from the Ledger binary with the service's own configuration (make ledger-verify). It recomputes every balance from the
/// postings and every journal's sum, prints one line per tenant (and per cell when there are cells) with what does not match, and only reads:
/// the nightly <see cref="BookIntegrityWorker"/> is what opens ops items. Amounts are printed as the difference, never as a balance.
/// Exit code 0 means every tenant is clean, 2 means drift was found, 1 means it could not run.
/// </summary>
public static class LedgerVerifyCommand
{
    public static async Task<int> RunAsync(IConfiguration configuration, TextWriter output, CancellationToken ct)
    {
        var connection = configuration["Postgres:ConnectionString"];
        if (string.IsNullOrWhiteSpace(connection))
        {
            await output.WriteLineAsync("Postgres:ConnectionString is not set: an in-memory book lives only inside the service process and has nothing to verify.");
            return 1;
        }

        var topology = LedgerCellTopology.Read(configuration, TenantCatalog.From(configuration));
        IReadOnlyList<TenantBookCheck> tenants;
        if (topology is null)
        {
            await using var dataSource = NpgsqlDataSource.Create(connection);
            tenants = await new PostgresJournalStore(dataSource).VerifyAsync(ct);
        }
        else
        {
            await using var cells = new LedgerCells(topology);
            tenants = await new CellsBookIntegrity(cells).VerifyAsync(ct);
        }

        return await PrintAsync(tenants, output);
    }

    public static async Task<int> PrintAsync(IReadOnlyList<TenantBookCheck> tenants, TextWriter output)
    {
        foreach (var tenant in tenants)
        {
            var name = tenant.Cell is null ? tenant.TenantId : $"{tenant.TenantId} in cell {tenant.Cell}";
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"tenant {name}: {Counted(tenant.Accounts, "account", "accounts")}, {Counted(tenant.Journals, "journal", "journals")}, {(tenant.Clean ? "clean" : "DRIFT")}"));
            foreach (var drift in tenant.Drifts)
            {
                var what = drift.Stored is null ? "no balance row, so the book is" : "the stored balance is";
                await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                    $"  account {drift.Account}: {what} off by {Signed(drift.Difference)} from the sum of its postings"));
            }

            foreach (var journal in tenant.Unbalanced)
            {
                var what = journal.Lines == 0
                    ? "no lines left"
                    : string.Create(CultureInfo.InvariantCulture, $"{Counted(journal.Lines, "line that adds", "lines that add")} up to {Signed(journal.Sum)} instead of zero");
                await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"  journal {journal.Reference} ({journal.JournalId:N}): {what}"));
            }
        }

        var drifts = tenants.Sum(t => t.Drifts.Count);
        var unbalanced = tenants.Sum(t => t.Unbalanced.Count);
        if (drifts == 0 && unbalanced == 0)
        {
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"outcome: clean, {Counted(tenants.Count, "tenant", "tenants")}, every balance matches its postings and every journal adds up to zero"));
            return 0;
        }

        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"outcome: drift, {Counted(drifts, "account whose balance does not match its postings", "accounts whose balance does not match their postings")} and {Counted(unbalanced, "journal that does not add up to zero", "journals that do not add up to zero")}"));
        return 2;
    }

    private static string Counted(long count, string one, string many) => BookIntegrityCheck.Counted(count, one, many);

    private static string Signed(Int128 value) => value > 0 ? "+" + value.ToString(CultureInfo.InvariantCulture) : value.ToString(CultureInfo.InvariantCulture);
}
