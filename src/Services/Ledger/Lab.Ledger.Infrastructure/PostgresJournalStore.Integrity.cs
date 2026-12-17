using System.Data;
using Lab.Ledger.Application;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

public sealed partial class PostgresJournalStore : IBookIntegrity
{
    /// <summary>
    /// Every account whose balance row differs from the sum of its postings, and every journal that does not add up to zero, per tenant.
    /// The sums are compared as numeric inside Postgres and only clamped to 64 bits for the report, so an amount edited to overflow the sum
    /// still shows up. A posting whose journal row is gone still counts against its account, under the tenant its account name carries.
    /// </summary>
    private const string DriftSql = """
        WITH lines AS (
            SELECT COALESCE(j.tenant_id, split_part(p.account, ':', 1)) AS tenant_id, p.account, SUM(p.amount) AS total
              FROM ledger_postings p LEFT JOIN ledger_journals j ON j.id = p.journal_id
             GROUP BY 1, 2),
        sides AS (
            SELECT COALESCE(b.tenant_id, l.tenant_id) AS tenant_id, COALESCE(b.account, l.account) AS account, b.balance AS stored,
                   COALESCE(l.total, 0) AS from_lines
              FROM ledger_balances b FULL JOIN lines l ON l.account = b.account AND l.tenant_id = b.tenant_id)
        SELECT tenant_id, account, stored, LEAST(GREATEST(from_lines, -9223372036854775808), 9223372036854775807)::bigint
          FROM sides
         WHERE COALESCE(stored, 0) <> from_lines AND tenant_id = @t
         ORDER BY account
        """;

    /// <summary>
    /// Every journal that does not add up to zero or has no lines, except one the owner accepted with exactly the lines it has now (see
    /// <see cref="LedgerBookRepair.AcceptJournalAsync"/>). A line added to, changed in or removed from an accepted journal shows it again.
    /// </summary>
    private const string UnbalancedSql = $"""
        SELECT j.tenant_id, j.id, j.reference, LEAST(GREATEST(COALESCE(SUM(p.amount), 0), -9223372036854775808), 9223372036854775807)::bigint, COUNT(p.journal_id)::int
          FROM ledger_journals j
          LEFT JOIN ledger_postings p ON p.journal_id = j.id
          LEFT JOIN ledger_accepted_journals a ON a.journal_id = j.id
         WHERE j.tenant_id = @t
         GROUP BY j.tenant_id, j.id, j.reference, a.fingerprint
        HAVING (COALESCE(SUM(p.amount), 0) <> 0 OR COUNT(p.journal_id) = 0)
           AND a.fingerprint IS DISTINCT FROM {LinesFingerprint}
         ORDER BY j.reference
        """;

    /// <summary>
    /// Every tenant the check visits: the registry the service fills as it posts, and every tenant the book's own rows name. Under row level
    /// security a transaction with no tenant sees none of those rows, so the service's role reads the registry; an owner that bypasses it
    /// also finds a tenant that only a row written behind the service names.
    /// </summary>
    private const string TenantsSql = """
        SELECT tenant_id FROM ledger_tenants
        UNION SELECT tenant_id FROM ledger_journals
        UNION SELECT tenant_id FROM ledger_balances
        UNION SELECT split_part(account, ':', 1) FROM ledger_postings
        """;

    /// <summary>
    /// The lines of one journal, in order, as one hash: what an acceptance pins down. The account goes in with its length in front, so no
    /// account name, whatever separators it carries, can make two different sets of lines read as the same text.
    /// </summary>
    internal const string LinesFingerprint = "md5(COALESCE(string_agg(p.line || ':' || length(p.account) || ':' || p.account || ':' || p.amount, ',' ORDER BY p.line), ''))";

    /// <summary>
    /// One REPEATABLE READ READ ONLY snapshot for the whole book. The transaction enters each tenant in turn (see
    /// <see cref="LedgerTenantSession.EnterAsync"/>), so under row level security every query sees exactly one tenant's rows, and every query
    /// also filters by that tenant, so an owner that bypasses row level security gets the same answer.
    /// </summary>
    public async Task<IReadOnlyList<TenantBookCheck>> VerifyAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await Run(connection, transaction, "SET TRANSACTION READ ONLY", ct);

        var tenants = new List<string>();
        await using (var command = new NpgsqlCommand(TenantsSql, connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                tenants.Add(reader.GetString(0));
            }
        }

        var checks = new List<TenantBookCheck>();
        foreach (var tenant in tenants.Where(t => !string.IsNullOrWhiteSpace(t)).Order(StringComparer.Ordinal))
        {
            await LedgerTenantSession.EnterAsync(connection, transaction, tenant, ct);
            var accounts = await CountAsync(connection, transaction, "SELECT COUNT(*) FROM ledger_balances WHERE tenant_id = @t", tenant, ct);
            var journals = await CountAsync(connection, transaction, "SELECT COUNT(*) FROM ledger_journals WHERE tenant_id = @t", tenant, ct);

            var drifts = new List<BalanceDrift>();
            await using (var command = new NpgsqlCommand(DriftSql, connection, transaction))
            {
                command.Parameters.AddWithValue("t", tenant);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    drifts.Add(new BalanceDrift(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.GetInt64(3)));
                }
            }

            var unbalanced = new List<UnbalancedJournal>();
            await using (var command = new NpgsqlCommand(UnbalancedSql, connection, transaction))
            {
                command.Parameters.AddWithValue("t", tenant);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    unbalanced.Add(new UnbalancedJournal(reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt32(4)));
                }
            }

            if (accounts > 0 || journals > 0 || drifts.Count > 0 || unbalanced.Count > 0)
            {
                checks.Add(new TenantBookCheck(null, tenant, accounts, journals, drifts, unbalanced));
            }
        }

        await transaction.CommitAsync(ct);
        return checks;
    }

    private static async Task<long> CountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, string tenant, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("t", tenant);
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }
}

/// <summary>The check over every cell, each in its own snapshot. A tenant that moved keeps its old copy in the source cell, and that copy is checked too.</summary>
public sealed class CellsBookIntegrity(LedgerCells cells) : IBookIntegrity
{
    public async Task<IReadOnlyList<TenantBookCheck>> VerifyAsync(CancellationToken ct)
    {
        var all = new List<TenantBookCheck>();
        foreach (var (cell, store) in cells.Stores.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            all.AddRange((await store.VerifyAsync(ct)).Select(t => t with { Cell = cell }));
        }

        return all;
    }
}
