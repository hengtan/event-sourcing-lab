using System.Data;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// Tells Postgres which tenant a ledger transaction works for. Every store call opens its own transaction and runs
/// <c>set_config('lab.tenant', tenant, true)</c> first, which is <c>SET LOCAL</c>: the value ends with the transaction, so a pooled connection
/// never carries one tenant into the next request. Where the row level security of <see cref="LedgerRowSecurity"/> is on, Postgres then shows
/// and accepts only that tenant's rows, whatever the statement's WHERE says, and a transaction that never named a tenant sees no rows at all.
/// The tenant comes from the call itself: the tenant argument, the journal's tenant, or the first segment of an account name (see
/// <c>AccountCode</c>), never from a value the request could pick for another tenant.
/// </summary>
public static class LedgerTenantSession
{
    public const string Setting = "lab.tenant";

    /// <summary>The tenant an account belongs to: accounts are named tenant:kind:owner:currency.</summary>
    public static string OfAccount(string account)
    {
        var colon = account.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 ? account : account[..colon];
    }

    public static async Task<NpgsqlTransaction> BeginAsync(NpgsqlConnection connection, string tenant, CancellationToken ct, IsolationLevel isolation = IsolationLevel.Unspecified)
    {
        var transaction = await connection.BeginTransactionAsync(isolation, ct);
        await EnterAsync(connection, transaction, tenant, ct);
        return transaction;
    }

    /// <summary>Switches the transaction to another tenant. The snapshot stays the same, so a REPEATABLE READ check can visit every tenant in one.</summary>
    public static async Task EnterAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string tenant, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        await using var command = new NpgsqlCommand($"SELECT set_config('{Setting}', @tenant, true)", connection, transaction);
        command.Parameters.AddWithValue("tenant", tenant);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Runs <paramref name="work"/> in a transaction of its own for <paramref name="tenant"/> and commits it.</summary>
    public static async Task<T> RunAsync<T>(NpgsqlDataSource dataSource, string tenant, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await BeginAsync(connection, tenant, ct);
        var result = await work(connection, transaction);
        await transaction.CommitAsync(ct);
        return result;
    }
}

/// <summary>
/// Row level security on the four tables that hold a tenant's money and ops queue. Each table gets ENABLE and FORCE ROW LEVEL SECURITY and one
/// policy, <c>ledger_tenant_isolation</c>, for every command and every role: a row is visible, and may be written, only when its tenant is
/// the one the transaction named in <c>lab.tenant</c> (see <see cref="LedgerTenantSession"/>). An unset or empty setting matches nothing.
/// A posting has no tenant column, so its tenant is the first segment of its account, and a new posting must also hang off a journal the
/// tenant can see, which a journal of another tenant never is. FORCE binds the tables' owner as well, unless the owner is a superuser, which
/// Postgres never subjects to row level security. The migration applies this after the schema, and the service refuses to start without it.
/// </summary>
public static class LedgerRowSecurity
{
    public const string Policy = "ledger_tenant_isolation";

    private const string Current = "NULLIF(current_setting('lab.tenant', true), '')";

    /// <summary>Each protected table and the expression that says which tenant a row belongs to.</summary>
    public static readonly IReadOnlyList<(string Table, string Tenant)> Tables =
    [
        ("ledger_journals", "tenant_id"),
        ("ledger_postings", "split_part(account, ':', 1)"),
        ("ledger_balances", "tenant_id"),
        ("ledger_ops_items", "tenant_id"),
    ];

    /// <summary>Lifts FORCE before the schema runs, so an owner that is not a superuser can still backfill the tenant registry from every row.</summary>
    public static readonly string Lift = string.Concat(Tables.Select(t => $"ALTER TABLE IF EXISTS {t.Table} NO FORCE ROW LEVEL SECURITY;\n"));

    public static readonly string Schema =
        """
        INSERT INTO ledger_tenants (tenant_id)
        SELECT tenant_id FROM ledger_journals
        UNION SELECT tenant_id FROM ledger_balances
        UNION SELECT split_part(account, ':', 1) FROM ledger_postings
        UNION SELECT tenant_id FROM ledger_ops_items
        ON CONFLICT (tenant_id) DO NOTHING;

        """
        + string.Concat(Tables.Select(t => $"""
            ALTER TABLE {t.Table} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {t.Table} FORCE ROW LEVEL SECURITY;
            DROP POLICY IF EXISTS {Policy} ON {t.Table};
            CREATE POLICY {Policy} ON {t.Table} USING ({t.Tenant} = {Current}) WITH CHECK ({t.Tenant} = {Current}{(t.Table == "ledger_postings" ? " AND EXISTS (SELECT 1 FROM ledger_journals j WHERE j.id = journal_id)" : string.Empty)});

            """));
}
