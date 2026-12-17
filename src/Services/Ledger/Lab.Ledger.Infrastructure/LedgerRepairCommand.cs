using System.Globalization;
using Lab.Ledger.Application;
using Lab.Tenancy;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// <c>correct-journal &lt;tenant&gt; &lt;reference&gt; &lt;account&gt; [&lt;reference&gt; &lt;account&gt; ...] &lt;reason&gt;</c>, <c>repair-balances</c> and
/// <c>accept-journal &lt;tenant&gt; &lt;reference&gt; &lt;reason&gt;</c>, run from the Ledger binary as the migration
/// owner (Postgres:MigrationConnectionString), the same one-shot job that runs <c>migrate</c>. Each one prints what it changed as a difference,
/// never as a balance, and then runs the same check as <c>verify</c> on the result. Exit code 0 means the book is clean afterwards, 2 means the
/// command ran but something is still reported, and 1 means it was refused and nothing changed.
/// </summary>
public static class LedgerRepairCommand
{
    public static async Task<int> RunAsync(IReadOnlyList<string> args, IConfiguration configuration, TextWriter output, CancellationToken ct)
    {
        if (Refusal(args, configuration) is { } refusal)
        {
            await output.WriteLineAsync($"refused: {refusal}");
            return 1;
        }

        var ownerConnection = new NpgsqlConnectionStringBuilder(configuration["Postgres:MigrationConnectionString"]!);
        await output.WriteLineAsync($"ledger {args[0]}: database {ownerConnection.Database}, as the owner {ownerConnection.Username}");
        await using var owner = NpgsqlDataSource.Create(ownerConnection.ConnectionString);
        if (await BlindToOtherTenantsAsync(owner, ct) is { } blind)
        {
            await output.WriteLineAsync($"refused: {blind}");
            await output.WriteLineAsync("outcome: refused, nothing was read or changed");
            return 1;
        }

        if (args[0] == "repair-balances")
        {
            var rebuild = await LedgerBookRepair.RebuildBalancesAsync(owner, ct);
            if (!rebuild.Succeeded)
            {
                foreach (var reason in rebuild.Refusals)
                {
                    await output.WriteLineAsync($"refused: {reason}");
                }

                await output.WriteLineAsync("outcome: refused, the transaction was rolled back and no balance changed");
                return 1;
            }

            foreach (var row in rebuild.Rebuilt)
            {
                await output.WriteLineAsync(Describe(row));
            }

            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"rebuilt {BookIntegrityCheck.Counted(rebuild.Rebuilt.Count, "balance row", "balance rows")} from the postings; no journal or line changed"));
        }
        else if (args[0] == "correct-journal")
        {
            var (journals, reason) = JournalsToCorrect(args);
            var (corrected, why) = await LedgerBookRepair.CorrectJournalsAsync(owner, args[1], journals, reason, TimeProvider.System, ct);
            if (corrected is null)
            {
                await output.WriteLineAsync($"refused: {why}");
                await output.WriteLineAsync("outcome: refused, the transaction was rolled back and nothing was booked");
                return 1;
            }

            foreach (var journal in corrected)
            {
                await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                    $"booked {journal.CorrectionReference}: {Signed(journal.TakenBack)} on {journal.Account} and {Signed(-(Int128)journal.TakenBack)} on {journal.Suspense}"));
            }

            foreach (var row in corrected.SelectMany(c => c.Balances).DistinctBy(b => b.Account))
            {
                await output.WriteLineAsync(row.Stored is null ? $"  account {row.Account}: had no balance row, so one was added from its postings" : Describe(row));
            }

            foreach (var journal in corrected)
            {
                await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                    $"accepted journal {journal.Accepted.Reference} ({journal.Accepted.JournalId:N}) of tenant {args[1]} with {BookIntegrityCheck.Counted(journal.Accepted.Lines, "line", "lines")} adding up to {Signed(journal.Accepted.Sum)}, corrected by {journal.CorrectionReference}; a change to its lines reports it again"));
            }
        }
        else
        {
            var (accepted, why) = await LedgerBookRepair.AcceptJournalAsync(owner, args[1], args[2], string.Join(' ', args.Skip(3)), ct);
            if (accepted is null)
            {
                await output.WriteLineAsync($"refused: {why}");
                await output.WriteLineAsync("outcome: refused, nothing was recorded");
                return 1;
            }

            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"accepted journal {accepted.Reference} ({accepted.JournalId:N}) of tenant {args[1]} with {BookIntegrityCheck.Counted(accepted.Lines, "line", "lines")} adding up to {Signed(accepted.Sum)}; a change to its lines reports it again"));
        }

        return await LedgerVerifyCommand.PrintAsync(await new PostgresJournalStore(owner).VerifyAsync(ct), output);
    }

    /// <summary>
    /// The journals a correct-journal command names and its reason. The first reference and account are always a pair; after them, a word
    /// followed by an account code of the tenant (tenant:kind:owner:currency) is another pair, and the words left are the reason.
    /// </summary>
    public static (IReadOnlyList<JournalToCorrect> Journals, string Reason) JournalsToCorrect(IReadOnlyList<string> args)
    {
        var journals = new List<JournalToCorrect> { new(args[2], args[3]) };
        var next = 4;
        while (next + 1 < args.Count && args[next + 1].Split(':') is [var tenant, _, _, _] && tenant == args[1])
        {
            journals.Add(new JournalToCorrect(args[next], args[next + 1]));
            next += 2;
        }

        return (journals, string.Join(' ', args.Skip(next)));
    }

    /// <summary>Why the command cannot run, before anything connects. Null when it can.</summary>
    public static string? Refusal(IReadOnlyList<string> args, IConfiguration configuration)
    {
        if (args is not ["repair-balances"] && args is not ["accept-journal", _, _, _, ..] && args is not ["correct-journal", _, _, _, _, ..])
        {
            return "use repair-balances, correct-journal <tenant> <reference> <account> <reason> (repeat <reference> <account> before the reason to correct journals that share an account in one run), or accept-journal <tenant> <reference> <reason>";
        }

        if (LedgerCellTopology.Read(configuration, TenantCatalog.From(configuration)) is not null)
        {
            return "Ledger:Cells is configured. Repairs cover the single journal store the containers run.";
        }

        var ownerConnection = configuration["Postgres:MigrationConnectionString"];
        return string.IsNullOrWhiteSpace(ownerConnection)
            ? "set Postgres:MigrationConnectionString to the migration owner; the service's own role may not repair the book"
            : null;
    }

    /// <summary>
    /// Why the owner cannot repair the book: forced row level security binds an owner that is neither a superuser nor BYPASSRLS, and with no
    /// tenant declared it would see no journal, line or balance, so a rebuild would find nothing to do and a check would call the book clean.
    /// Null when the owner sees every tenant's rows.
    /// </summary>
    public static async Task<string?> BlindToOtherTenantsAsync(NpgsqlDataSource owner, CancellationToken ct)
    {
        await using var command = owner.CreateCommand("SELECT current_user::text, rolsuper OR rolbypassrls FROM pg_roles WHERE rolname = current_user");
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return reader.GetBoolean(1)
            ? null
            : $"the owner {reader.GetString(0)} is neither a superuser nor BYPASSRLS, so the forced row level security on the book hides every tenant's rows from it and a repair would see an empty book; run it as an owner that bypasses row level security";
    }

    private static string Describe(RebuiltBalance row)
    {
        if (row.Stored is null)
        {
            return $"  account {row.Account}: the missing balance row was added from its postings";
        }

        if (row.Moved == 0 && string.Equals(row.StoredTenant, row.TenantId, StringComparison.Ordinal))
        {
            return $"  account {row.Account}: the stored balance already matched its postings and did not move";
        }

        var moved = row.Moved == 0 ? string.Empty : $"moved by {Signed(row.Moved)}";
        var tenant = string.Equals(row.StoredTenant, row.TenantId, StringComparison.Ordinal) ? string.Empty : $"moved from tenant {row.StoredTenant} to {row.TenantId}";
        return $"  account {row.Account}: the stored balance {string.Join(" and ", new[] { moved, tenant }.Where(s => s.Length > 0))} to match its postings";
    }

    internal static string Signed(Int128 value) => value > 0 ? "+" + value.ToString(CultureInfo.InvariantCulture) : value.ToString(CultureInfo.InvariantCulture);
}
