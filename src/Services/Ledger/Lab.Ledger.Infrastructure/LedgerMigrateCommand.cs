using Lab.Tenancy;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// <c>migrate</c>, run from the Ledger binary before the service starts, as a one-shot job. Postgres:MigrationConnectionString is the
/// migration owner and Postgres:ConnectionString is the service's own connection, whose user becomes the application role and whose password
/// that role gets. Both must point at the same database. Exit code 0 means migrated, 1 means refused or misconfigured, and nothing changed.
/// </summary>
public static class LedgerMigrateCommand
{
    public static async Task<int> RunAsync(IConfiguration configuration, TextWriter output, CancellationToken ct)
    {
        if (Refusal(configuration) is { } refusal)
        {
            await output.WriteLineAsync($"refused: {refusal}");
            return 1;
        }

        var app = LedgerAppRole.From(configuration["Postgres:ConnectionString"]!);
        var ownerConnection = new NpgsqlConnectionStringBuilder(configuration["Postgres:MigrationConnectionString"]!);
        await output.WriteLineAsync($"ledger migrate: database {ownerConnection.Database}, owner {ownerConnection.Username}, application role {app.Name}");

        await using var owner = NpgsqlDataSource.Create(ownerConnection.ConnectionString);
        var result = await LedgerMigration.ApplyAsync(owner, app, ct);
        if (!result.Succeeded)
        {
            foreach (var violation in result.Violations)
            {
                await output.WriteLineAsync($"refused: {violation}");
            }

            await output.WriteLineAsync("outcome: refused, the transaction was rolled back and nothing changed");
            return 1;
        }

        await output.WriteLineAsync("schema applied as the owner: journals, postings, balances, fences, ops items, fund hold schedule, idempotency keys, accepted journals, the append-only and no-truncate triggers, and their functions with a pinned search_path");
        await output.WriteLineAsync($"role {app.Name} {(result.RoleCreated ? "created" : "already there")}: login only, no superuser, createdb, createrole, replication or bypassrls, member of no other role, password set from Postgres:ConnectionString as a SCRAM verifier");
        foreach (var (table, privileges) in LedgerMigration.Grants)
        {
            await output.WriteLineAsync($"grant {table}: {privileges}");
        }

        await output.WriteLineAsync($"checked: {app.Name} is no superuser, owns no ledger table, cannot UPDATE or DELETE a journal or a posting, holds no privilege beyond the grants above whoever granted it, is a member of no role, and cannot create objects, not even temporary tables");
        await output.WriteLineAsync("outcome: migrated");
        return 0;
    }

    /// <summary>Why the configuration cannot be migrated, before anything connects. Null when it can.</summary>
    public static string? Refusal(IConfiguration configuration)
    {
        if (LedgerCellTopology.Read(configuration, TenantCatalog.From(configuration)) is not null)
        {
            return "Ledger:Cells is configured. The migration covers the single journal store the containers run; cells still apply their schema on startup.";
        }

        var appConnection = configuration["Postgres:ConnectionString"];
        var ownerConnection = configuration["Postgres:MigrationConnectionString"];
        if (string.IsNullOrWhiteSpace(appConnection) || string.IsNullOrWhiteSpace(ownerConnection))
        {
            return "set Postgres:MigrationConnectionString to the migration owner and Postgres:ConnectionString to the service's own role.";
        }

        var app = new NpgsqlConnectionStringBuilder(appConnection);
        var owner = new NpgsqlConnectionStringBuilder(ownerConnection);
        if (string.IsNullOrWhiteSpace(app.Username) || string.IsNullOrWhiteSpace(owner.Username))
        {
            return "both connection strings must name their user.";
        }

        if (string.Equals(app.Username, owner.Username, StringComparison.Ordinal))
        {
            return $"the service and the migration both connect as {app.Username}, which leaves the service able to change the book; give the service its own role.";
        }

        if (!string.Equals(app.Database, owner.Database, StringComparison.Ordinal))
        {
            return $"the service connects to database {app.Database} and the migration to {owner.Database}; the grants would land in the wrong database.";
        }

        if (string.IsNullOrEmpty(app.Password))
        {
            return $"Postgres:ConnectionString has no password for {app.Username}, so the service could not log in as the role this would create; set one (LEDGER_APP_PASSWORD in the compose files).";
        }

        if (app.Password.Any(c => c is < ' ' or > '~'))
        {
            return $"the password for {app.Username} must be printable ASCII, because the migration stores its SCRAM verifier and Postgres prepares any other password differently at login.";
        }

        return null;
    }
}
