using Lab.Ledger.Domain;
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
/// What correct-journal did in one transaction: booked <paramref name="CorrectionReference"/>, which moves <paramref name="TakenBack"/> onto
/// <paramref name="Account"/> and the opposite onto the tenant's suspense account, rebuilt both balances from their postings, and accepted the
/// unbalanced journal.
/// </summary>
public sealed record JournalCorrection(
    JournalAcceptance Accepted, string CorrectionReference, string Account, string Suspense, long TakenBack, IReadOnlyList<RebuiltBalance> Balances);

/// <summary>
/// What the owner does after the book integrity check finds an incident, because nothing the service books can clear it. The service writes
/// every journal's postings and the balances they move in one transaction, so a correcting journal moves both sides by the same amount and
/// leaves a drift exactly where it was, and it never adds a line to an existing journal. Every operation runs as the migration owner, and the
/// application role holds no privilege on ledger_accepted_journals beyond SELECT, so the service cannot accept a journal. That does not make
/// the nightly check independent of the service, since the check runs inside it: the verify command, run out of band, is that signal.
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
         WHERE (b.account IS NULL AND l.total <> 0) OR b.balance <> COALESCE(l.total, 0) OR b.tenant_id <> COALESCE(l.tenant_id, b.tenant_id)
         ORDER BY 1
        """;

    /// <summary>
    /// Every account with a line the book cannot vouch for: a line of a journal that does not add up to zero and that no acceptance pins with
    /// the lines it has now, or a line whose journal row is gone. Summing such an account's postings would turn the edit into money.
    /// </summary>
    private const string UnvouchedLines = $"""
        WITH open_journals AS (
            SELECT j.id
              FROM ledger_journals j
              JOIN ledger_postings p ON p.journal_id = j.id
              LEFT JOIN ledger_accepted_journals a ON a.journal_id = j.id
             GROUP BY j.id, a.fingerprint
            HAVING SUM(p.amount) <> 0 AND a.fingerprint IS DISTINCT FROM {PostgresJournalStore.LinesFingerprint})
        SELECT DISTINCT p.account, j.tenant_id, j.reference
          FROM ledger_postings p LEFT JOIN ledger_journals j ON j.id = p.journal_id
         WHERE j.id IS NULL OR p.journal_id IN (SELECT id FROM open_journals)
         ORDER BY 1, 2 NULLS FIRST, 3
        """;

    /// <summary>
    /// Makes every balance row equal to what its postings add up to, under the tenant of their journals, and adds the rows that are missing.
    /// The postings are the book and the balance row is only their running total, so this changes no journal and no line. It locks the three
    /// book tables in SHARE mode first: a write in flight finishes before the sums are read, and the next one waits until the rebuild commits.
    /// Nothing changes when an account to rebuild has a line of a journal that does not add up to zero and was neither corrected nor accepted,
    /// or a line whose journal is gone, when its postings carry two tenants, add up beyond 64 bits, or add up to a negative amount on an account
    /// that may never go negative, because each of those means a journal behind it is wrong and has to be dealt with first. The first case is
    /// the one that matters for money: a line edited to add 7.00 to a wallet leaves the stored balance right and the postings wrong, and
    /// rebuilding from them would hand the customer the 7.00. correct-journal is what deals with it.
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

        var unvouched = new List<(string Account, string? TenantId, string? Reference)>();
        var refusals = drifted
            .SelectMany(d => unvouched.Where(u => u.Account == d.Row.Account).Select(Unvouched))
            .Concat(drifted.SelectMany(d => new[]
            {
                d.Tenants > 1 ? $"the postings of {d.Row.Account} belong to journals of more than one tenant" : null,
                d.Fits ? null : $"the postings of {d.Row.Account} add up beyond 64 bits",
            }))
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

    /// <summary>
    /// Records that the owner knows a journal does not add up to zero and has settled it some other way, so the check stops reporting it. It
    /// books nothing and checks nothing about money: the reason is the owner's word, and repair-balances will trust that journal's lines from
    /// then on. For a line changed by an amount, use <see cref="CorrectJournalAsync"/>, which books the correction and accepts in one step.
    /// The acceptance pins the journal's lines, so any later change to them reports it again.
    /// Returns no acceptance, and the reason as the refusal, when the journal does not exist or already adds up to zero.
    /// </summary>
    public static async Task<(JournalAcceptance? Accepted, string? Refusal)> AcceptJournalAsync(
        NpgsqlDataSource owner, string tenantId, string reference, string reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return (null, "give the reason the journal is accepted, naming the incident and how its money was settled");
        }

        await using var connection = await owner.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        if (await AcceptAsync(connection, transaction, tenantId, reference, reason, ct) is { } accepted)
        {
            await transaction.CommitAsync(ct);
            return (accepted, null);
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

    private const string TargetSql = $"""
        SELECT j.id, j.currency, COUNT(p.journal_id)::int,
               CASE WHEN COALESCE(SUM(p.amount), 0) BETWEEN -9223372036854775807 AND 9223372036854775807 THEN COALESCE(SUM(p.amount), 0)::bigint END,
               a.fingerprint IS NOT DISTINCT FROM {PostgresJournalStore.LinesFingerprint},
               COALESCE(bool_or(p.account = @account), false)
          FROM ledger_journals j
          LEFT JOIN ledger_postings p ON p.journal_id = j.id
          LEFT JOIN ledger_accepted_journals a ON a.journal_id = j.id
         WHERE j.tenant_id = @tenant AND j.reference = @reference
         GROUP BY j.id, j.currency, a.fingerprint
        """;

    private const string BalanceFromPostingsSql = """
        SELECT b.tenant_id, b.balance,
               CASE WHEN s.total BETWEEN -9223372036854775808 AND 9223372036854775807 THEN s.total::bigint END
          FROM (SELECT COALESCE(SUM(amount), 0) AS total FROM ledger_postings WHERE account = @a) s
          LEFT JOIN ledger_balances b ON b.account = @a
        """;

    /// <summary>
    /// The accounts of one journal whose postings add up to exactly the journal's difference more than their stored balance: the trace a line
    /// edited alone leaves on its own account. A correction named on another account would take the difference from a customer who never got it.
    /// </summary>
    private const string DriftedBySql = """
        SELECT a.account
          FROM (SELECT DISTINCT account FROM ledger_postings WHERE journal_id = @journal) a
          LEFT JOIN ledger_balances b ON b.account = a.account
         WHERE (SELECT SUM(p.amount) FROM ledger_postings p WHERE p.account = a.account) - COALESCE(b.balance, 0) = @sum
         ORDER BY 1
        """;

    /// <summary>The prefix of the journal that correct-journal books for an incident, followed by the reference of the journal it corrects.</summary>
    public const string CorrectionPrefix = "correction:";

    /// <summary>
    /// Closes the incident of a journal whose lines were changed from outside the service, in one transaction as the owner. It books a
    /// balanced journal, correction:&lt;reference&gt;, that takes the journal's whole difference back off <paramref name="account"/>, which has
    /// to be one of the journal's own lines, and moves it to the tenant's suspense account (<see cref="AccountCode.Suspense"/>). It then sets
    /// the stored balance of both accounts to what their postings add up to and accepts the journal with the reason and the correction's
    /// reference. So when only the line was edited, the stored balance the service spends against was already right and stays where it was;
    /// when the balance was edited along with the line, it comes back. Either way the edit never becomes money a customer can spend, and the
    /// amount stays visible on the suspense account. It locks the three book tables in SHARE ROW EXCLUSIVE mode first, so no journal moves while
    /// it runs. Nothing changes when the journal is missing, adds up to zero, has no lines, is already accepted, does not have a line on the
    /// account, or when either account has another line the book cannot vouch for, or would end up negative or beyond 64 bits. It also refuses
    /// when another account of the journal drifts from its stored balance by exactly the journal's difference while the named one does not,
    /// because that is where the edited line is, and taking the difference off a customer who never received it would only move the damage.
    /// </summary>
    public static async Task<(JournalCorrection? Corrected, string? Refusal)> CorrectJournalAsync(
        NpgsqlDataSource owner, string tenantId, string reference, string account, string reason, TimeProvider time, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return (null, "give the reason for the correction, naming the incident");
        }

        await using var connection = await owner.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await ExecuteAsync(connection, transaction, "LOCK TABLE ledger_journals, ledger_postings, ledger_balances IN SHARE ROW EXCLUSIVE MODE", ct);

        var (refusal, journal) = await CorrectionOfAsync(connection, transaction, tenantId, reference, account, reason, time, ct);
        if (refusal is not null)
        {
            await transaction.RollbackAsync(ct);
            return (null, refusal);
        }

        var suspense = journal!.Postings[1].Account;
        var inserted = await ExecuteAsync(connection, transaction,
            "INSERT INTO ledger_journals (id, reference, tenant_id, currency, memo, at) VALUES (@id, @ref, @tenant, @ccy, @memo, @at) ON CONFLICT (tenant_id, reference) DO NOTHING",
            ct, ("id", journal.Id), ("ref", journal.Reference), ("tenant", tenantId), ("ccy", journal.Currency), ("memo", journal.Memo), ("at", journal.At));
        if (inserted == 0)
        {
            await transaction.RollbackAsync(ct);
            return (null, $"tenant {tenantId} already has a journal {journal.Reference}; a journal is corrected once, so find out why it changed again");
        }

        for (var line = 0; line < journal.Postings.Count; line++)
        {
            await ExecuteAsync(connection, transaction, "INSERT INTO ledger_postings (journal_id, line, account, amount) VALUES (@j, @l, @a, @m)", ct,
                ("j", journal.Id), ("l", line), ("a", journal.Postings[line].Account), ("m", journal.Postings[line].Amount));
        }

        var balances = new List<RebuiltBalance>();
        foreach (var target in new[] { account, suspense })
        {
            var (balance, why) = await BalanceFromPostingsAsync(connection, transaction, target, tenantId, ct);
            if (why is not null)
            {
                await transaction.RollbackAsync(ct);
                return (null, why);
            }

            balances.Add(balance!);
        }

        var accepted = await AcceptAsync(connection, transaction, tenantId, reference, $"{reason.Trim()} (corrected by {journal.Reference})", ct);
        await transaction.CommitAsync(ct);
        return (new JournalCorrection(accepted!, journal.Reference, account, suspense, journal.Postings[0].Amount, balances), null);
    }

    private static async Task<(string? Refusal, Journal? Correction)> CorrectionOfAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string tenantId, string reference, string account, string reason, TimeProvider time, CancellationToken ct)
    {
        (Guid Id, string Currency, int Lines, long? Sum, bool Accepted, bool OnJournal)? target = null;
        await using (var command = new NpgsqlCommand(TargetSql, connection, transaction))
        {
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("reference", reference);
            command.Parameters.AddWithValue("account", account);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                target = (reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.IsDBNull(3) ? null : reader.GetInt64(3), reader.GetBoolean(4), reader.GetBoolean(5));
            }
        }

        var refusal = target switch
        {
            null => $"tenant {tenantId} has no journal {reference}",
            { Lines: 0 } => $"journal {reference} of tenant {tenantId} has no lines left; insert them back from a backup as the owner",
            { Sum: null } => $"the lines of journal {reference} of tenant {tenantId} add up beyond 64 bits",
            { Sum: 0 } => $"journal {reference} of tenant {tenantId} adds up to zero, so there is nothing to correct",
            { Accepted: true } => $"journal {reference} of tenant {tenantId} was already accepted with the lines it has now",
            { OnJournal: false } => $"journal {reference} of tenant {tenantId} has no line on {account}; name the account whose line was changed",
            _ => null,
        };
        if (refusal is not null)
        {
            return (refusal, null);
        }

        var suspense = AccountCode.Suspense(tenantId, target!.Value.Currency);
        var unvouched = (await UnvouchedAsync(connection, transaction, ct))
            .Where(u => (u.Account == account || u.Account == suspense) && !(u.TenantId == tenantId && u.Reference == reference))
            .Select(Unvouched)
            .ToList();
        if (unvouched.Count > 0)
        {
            return (string.Join("; ", unvouched), null);
        }

        var sum = target.Value.Sum!.Value;
        var edited = await DriftedByAsync(connection, transaction, target.Value.Id, sum, ct);
        if (edited.Count < 0 && !edited.Contains(account))
        {
            return ($"the line of journal {reference} that was changed is on {string.Join(" or ", edited)}, whose postings drift from the stored balance by the journal's {sum}, not on {account}; name that account", null);
        }

        var correction = Journal.Create(CorrectionPrefix + reference, tenantId, target.Value.Currency, $"Correction of {reference}", time.GetUtcNow(),
            [new Posting(account, sum), new Posting(suspense, -sum)]);
        return correction.IsFailure
            ? ($"the correction cannot be booked on {account}: {correction.Error.Message}", null)
            : (null, correction.Value);
    }

    private static async Task<(RebuiltBalance? Balance, string? Refusal)> BalanceFromPostingsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string account, string tenantId, CancellationToken ct)
    {
        string? storedTenant;
        long? stored;
        long? fromPostings;
        await using (var command = new NpgsqlCommand(BalanceFromPostingsSql, connection, transaction))
        {
            command.Parameters.AddWithValue("a", account);
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            storedTenant = reader.IsDBNull(0) ? null : reader.GetString(0);
            stored = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            fromPostings = reader.IsDBNull(2) ? null : reader.GetInt64(2);
        }

        if (fromPostings is not { } total)
        {
            return (null, $"the postings of {account} add up beyond 64 bits");
        }

        try
        {
            await ExecuteAsync(connection, transaction,
                "INSERT INTO ledger_balances (account, tenant_id, balance) VALUES (@a, @t, @b) ON CONFLICT (account) DO UPDATE SET balance = EXCLUDED.balance, tenant_id = EXCLUDED.tenant_id",
                ct, ("a", account), ("t", tenantId), ("b", total));
        }
        catch (PostgresException e) when (e.SqlState == NegativeBalance)
        {
            return (null, $"the postings of {account} would add up to a negative balance after the correction, which that account may never hold");
        }

        return (new RebuiltBalance(account, storedTenant, stored, tenantId, total), null);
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

    private static async Task<JournalAcceptance?> AcceptAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string tenantId, string reference, string reason, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(AcceptSql, connection, transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("reference", reference);
        command.Parameters.AddWithValue("reason", reason);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new JournalAcceptance(reader.GetGuid(0), reference, reader.GetInt64(1), reader.GetInt32(2)) : null;
    }

    private static async Task<List<string>> DriftedByAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid journalId, long sum, CancellationToken ct)
    {
        var accounts = new List<string>();
        await using var command = new NpgsqlCommand(DriftedBySql, connection, transaction);
        command.Parameters.AddWithValue("journal", journalId);
        command.Parameters.AddWithValue("sum", sum);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            accounts.Add(reader.GetString(0));
        }

        return accounts;
    }

    private static async Task<List<(string Account, string? TenantId, string? Reference)>> UnvouchedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        var lines = new List<(string, string?, string?)>();
        await using var command = new NpgsqlCommand(UnvouchedLines, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            lines.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        }

        return lines;
    }

    private static string Unvouched((string Account, string? TenantId, string? Reference) line) =>
        line.Reference is null
            ? $"the postings of {line.Account} include lines whose journal is gone"
            : $"the postings of {line.Account} include journal {line.Reference} of tenant {line.TenantId}, which does not add up to zero; correct it with correct-journal first";

    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteNonQueryAsync(ct);
    }
}
