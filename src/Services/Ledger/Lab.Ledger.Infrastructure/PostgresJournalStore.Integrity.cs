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
         WHERE COALESCE(stored, 0) <> from_lines
         ORDER BY tenant_id, account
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
         GROUP BY j.tenant_id, j.id, j.reference, a.fingerprint
        HAVING (COALESCE(SUM(p.amount), 0) <> 0 OR COUNT(p.journal_id) = 0)
           AND a.fingerprint IS DISTINCT FROM {LinesFingerprint}
         ORDER BY j.tenant_id, j.reference
        """;

    /// <summary>
    /// The lines of one journal, in order, as one hash: what an acceptance pins down. The account goes in with its length in front, so no
    /// account name, whatever separators it carries, can make two different sets of lines read as the same text.
    /// </summary>
    internal const string LinesFingerprint = "md5(COALESCE(string_agg(p.line || ':' || length(p.account) || ':' || p.account || ':' || p.amount, ',' ORDER BY p.line), ''))";

    public async Task<IReadOnlyList<TenantBookCheck>> VerifyAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await Run(connection, transaction, "SET TRANSACTION READ ONLY", ct);

        var accounts = await CountsAsync(connection, transaction, "SELECT tenant_id, COUNT(*) FROM ledger_balances GROUP BY tenant_id", ct);
        var journals = await CountsAsync(connection, transaction, "SELECT tenant_id, COUNT(*) FROM ledger_journals GROUP BY tenant_id", ct);

        var drifts = new Dictionary<string, List<BalanceDrift>>(StringComparer.Ordinal);
        await using (var command = new NpgsqlCommand(DriftSql, connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                Bucket(drifts, reader.GetString(0)).Add(new BalanceDrift(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.GetInt64(3)));
            }
        }

        var unbalanced = new Dictionary<string, List<UnbalancedJournal>>(StringComparer.Ordinal);
        await using (var command = new NpgsqlCommand(UnbalancedSql, connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                Bucket(unbalanced, reader.GetString(0)).Add(new UnbalancedJournal(reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt32(4)));
            }
        }

        await transaction.CommitAsync(ct);
        return accounts.Keys.Union(journals.Keys).Union(drifts.Keys).Union(unbalanced.Keys)
            .Order(StringComparer.Ordinal)
            .Select(tenant => new TenantBookCheck(
                null, tenant, accounts.GetValueOrDefault(tenant), journals.GetValueOrDefault(tenant),
                drifts.TryGetValue(tenant, out var d) ? d : [], unbalanced.TryGetValue(tenant, out var u) ? u : []))
            .ToList();
    }

    private static async Task<Dictionary<string, long>> CountsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            counts[reader.GetString(0)] = reader.GetInt64(1);
        }

        return counts;
    }

    private static List<T> Bucket<T>(Dictionary<string, List<T>> buckets, string tenant)
    {
        if (!buckets.TryGetValue(tenant, out var list))
        {
            list = [];
            buckets[tenant] = list;
        }

        return list;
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
