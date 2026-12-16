using Npgsql;

namespace Lab.Ledger.Infrastructure;

/// <summary>One balance row the rebuild changed. <paramref name="Stored"/> is null when the row was missing and had to be added.</summary>
public sealed record RebuiltBalance(string Account, string? StoredTenant, long? Stored, string TenantId, long FromPostings)
{
    /// <summary>How far the stored balance moved to match its postings, never wrapped.</summary>
    public Int128 Moved => (Int128)FromPostings - (Stored ?? 0);
}

public sealed record BalanceRebuild(IReadOnlyList<RebuiltBalance> Rebuilt, IReadOnlyList<string> Refusals)
{
    public bool Succeeded => Refusals.Count == 0;
}

/// <summary>An unbalanced journal the owner accepted, pinned to the lines it had at that moment.</summary>
public sealed record JournalAcceptance(Guid JournalId, string Reference, long Sum, int Lines);

/// <summary>
/// What the owner does after the book integrity check finds an incident, because nothing the service books can clear it. The service writes
/// every journal's postings and the balances they move in one transaction, so a correcting journal moves both sides by the same amount and
/// leaves a drift exactly where it was, and it never adds a line to an existing journal. Both operations run as the migration owner: the
/// application role holds no privilege on ledger_accepted_journals beyond SELECT, so the service can never silence its own findings.
/// </summary>
public static class LedgerBookRepair
{
    private const string NegativeBalance = "23514";

    private const string DriftedRows = """
        WITH lines AS (
            SELECT p.account,
                   MIN(COALESCE(j.tenant_id, split_part(p.account, ':', 1))) AS tenant_id,
                   COUNT(DISTINCT COALESCE(j.tenant_id, split_part(p.account, ':', 1)))::int AS tenants,
                   SUM(p.amount) AS total
              FROM ledger_postings p LEFT JOIN ledger_journals j ON j.id = p.journal_id
             GROUP BY p.account)
        SELECT COALESCE(b.account, l.account), b.tenant_id, b.balance, COALESCE(l.tenant_id, b.tenant_id), COALESCE(l.tenants, 1),
               CASE WHEN COALESCE(l.total, 0) BETWEEN -9223372036854775808 AND 9223372036854775807 THEN COALESCE(l.total, 0)::bigint END
          FROM ledger_balances b FULL JOIN lines l ON l.account = b.account
         WHERE b.account IS NULL OR b.balance <> COALESCE(l.total, 0) OR b.tenant_id <> COALESCE(l.tenant_id, b.tenant_id)
         ORDER BY 1
        """;

    /// <summary>
    /// Makes every balance row equal to what its postings add up to, under the tenant of their journals, and adds the rows that are missing.
    /// The postings are the book and the balance row is only their running total, so this changes no journal and no line. It locks the three
    /// book tables in SHARE mode first: a write in flight finishes before the sums are read, and the next one waits until the rebuild commits.
    /// Nothing changes when an account's postings carry two tenants, add up beyond 64 bits, or add up to a negative amount on an account that
    /// may never go negative, because each of those means a journal behind it is wrong and has to be dealt with first.
    /// </summary>
    public static async Task<BalanceRebuild> RebuildBalancesAsync(NpgsqlDataSource owner, CancellationToken ct)
    {
        await using var connection = await owner.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await ExecuteAsync(connection, transaction, "LOCK TABLE ledger_journals, ledger_postings, ledger_balances IN SHARE MODE", ct);

        var drifted = new List<(RebuiltBalance Row, int Tenants, bool Fits)>();
        await using (var command = new NpgsqlCommand(DriftedRows, connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var fits = !reader.IsDBNull(5);
                drifted.Add((new RebuiltBalance(
                    reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetInt64(2),
                    reader.GetString(3),
                    fits ? reader.GetInt64(5) : 0), reader.GetInt32(4), fits));
            }
        }

        var refusals = drifted
            .SelectMany(d => new[]
            {
                d.Tenants > 1 ? $"the postings of {d.Row.Account} belong to journals of more than one tenant" : null,
                d.Fits ? null : $"the postings of {d.Row.Account} add up beyond 64 bits",
            })
            .OfType<string>()
            .ToList();
        if (refusals.Count > 0)
        {
            await transaction.RollbackAsync(ct);
            return new BalanceRebuild([], refusals);
        }

        foreach (var (row, _, _) in drifted)
        {
            try
            {
                await ExecuteAsync(connection, transaction, row.Stored is null
                        ? "INSERT INTO ledger_balances (account, tenant_id, balance) VALUES (@a, @t, @b)"
                        : "UPDATE ledger_balances SET balance = @b, tenant_id = @t WHERE account = @a",
                    ct, ("a", row.Account), ("t", row.TenantId), ("b", row.FromPostings));
            }
            catch (PostgresException e) when (e.SqlState == NegativeBalance)
            {
                await transaction.RollbackAsync(ct);
                return new BalanceRebuild([], [$"the postings of {row.Account} add up to a negative balance, which that account may never hold"]);
            }
        }

        await transaction.CommitAsync(ct);
        return new BalanceRebuild([.. drifted.Select(d => d.Row)], []);
    }

    private const string AcceptSql = $"""
        INSERT INTO ledger_accepted_journals (journal_id, total, lines, fingerprint, reason, accepted_by, at)
        SELECT j.id, COALESCE(SUM(p.amount), 0), COUNT(p.journal_id), {PostgresJournalStore.LinesFingerprint}, @reason, current_user, now()
          FROM ledger_journals j LEFT JOIN ledger_postings p ON p.journal_id = j.id
         WHERE j.tenant_id = @tenant AND j.reference = @reference
         GROUP BY j.id
        HAVING COALESCE(SUM(p.amount), 0) <> 0 OR COUNT(p.journal_id) = 0
        ON CONFLICT (journal_id) DO UPDATE
           SET total = EXCLUDED.total, lines = EXCLUDED.lines, fingerprint = EXCLUDED.fingerprint, reason = EXCLUDED.reason,
               accepted_by = EXCLUDED.accepted_by, at = EXCLUDED.at
        RETURNING journal_id, LEAST(GREATEST(total, -9223372036854775808), 9223372036854775807)::bigint, lines
        """;

    /// <summary>
    /// Records that the owner knows a journal does not add up to zero and has dealt with it, so the check stops reporting it. The book only
    /// grows, so the journal itself stays as it is: the money it created or lost is taken back by a correcting journal booked through the
    /// service, and the reason says which one. The acceptance pins the journal's lines, so any later change to them reports it again.
    /// Returns null with the reason in <paramref name="refusal"/> when the journal does not exist or already adds up to zero.
    /// </summary>
    public static async Task<(JournalAcceptance? Accepted, string? Refusal)> AcceptJournalAsync(
        NpgsqlDataSource owner, string tenantId, string reference, string reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return (null, "give the reason the journal is accepted, naming the incident and the correcting journal");
        }

        await using var connection = await owner.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var command = new NpgsqlCommand(AcceptSql, connection, transaction))
        {
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("reference", reference);
            command.Parameters.AddWithValue("reason", reason);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var accepted = new JournalAcceptance(reader.GetGuid(0), reference, reader.GetInt64(1), reader.GetInt32(2));
                await reader.DisposeAsync();
                await transaction.CommitAsync(ct);
                return (accepted, null);
            }
        }

        await using var exists = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM ledger_journals WHERE tenant_id = @tenant AND reference = @reference)", connection, transaction);
        exists.Parameters.AddWithValue("tenant", tenantId);
        exists.Parameters.AddWithValue("reference", reference);
        var found = (bool)(await exists.ExecuteScalarAsync(ct))!;
        await transaction.RollbackAsync(ct);
        return (null, found
            ? $"journal {reference} of tenant {tenantId} adds up to zero, so there is nothing to accept"
            : $"tenant {tenantId} has no journal {reference}");
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(ct);
    }
}
