using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

public enum FenceState
{
    Frozen,
    Moved,
}

public sealed record TenantFence(FenceState State, string? MovedTo);

public sealed partial class PostgresJournalStore
{
    private const int FenceLockClass = 7301;

    /// <summary>
    /// Every post takes the tenant's fence lock in shared mode and reads the fence inside its own transaction, so a write that started before
    /// a freeze finishes before the freeze commits, and a write that starts after it sees the fence and books nothing.
    /// </summary>
    private static async Task<Error?> FenceInsideAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string tenant, CancellationToken ct)
    {
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock_shared(@c, hashtext(@t))", connection, transaction))
        {
            lockCommand.Parameters.AddWithValue("c", FenceLockClass);
            lockCommand.Parameters.AddWithValue("t", tenant);
            await lockCommand.ExecuteNonQueryAsync(ct);
        }

        await using var read = new NpgsqlCommand("SELECT state FROM ledger_tenant_fences WHERE tenant_id = @t", connection, transaction);
        read.Parameters.AddWithValue("t", tenant);
        return await read.ExecuteScalarAsync(ct) switch
        {
            "frozen" => CellErrors.TenantMigrating,
            "moved" => CellErrors.TenantMoved,
            _ => null,
        };
    }

    /// <summary>
    /// Freezes the tenant in this store. It waits for every write of the tenant already in flight here to commit or roll back, and once it
    /// returns no new write of the tenant lands here until <see cref="UnfreezeAsync"/>. Moved is a freeze that never lifts: the tenant lives elsewhere.
    /// </summary>
    public async Task FreezeAsync(string tenant, FenceState state, string? movedTo, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await Run(connection, transaction, "SELECT pg_advisory_xact_lock(@c, hashtext(@t))", ct, ("c", FenceLockClass), ("t", tenant));
        await Run(connection, transaction,
            """
            INSERT INTO ledger_tenant_fences (tenant_id, state, moved_to, at) VALUES (@t, @s, @m, now())
            ON CONFLICT (tenant_id) DO UPDATE SET state = EXCLUDED.state, moved_to = EXCLUDED.moved_to, at = EXCLUDED.at
            """,
            ct, ("t", tenant), ("s", state == FenceState.Moved ? "moved" : "frozen"), ("m", (object?)movedTo ?? DBNull.Value));
        await transaction.CommitAsync(ct);
    }

    public async Task UnfreezeAsync(string tenant, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("DELETE FROM ledger_tenant_fences WHERE tenant_id = @t");
        command.Parameters.AddWithValue("t", tenant);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<TenantFence?> FenceOfAsync(string tenant, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT state, moved_to FROM ledger_tenant_fences WHERE tenant_id = @t");
        command.Parameters.AddWithValue("t", tenant);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new TenantFence(reader.GetString(0) == "moved" ? FenceState.Moved : FenceState.Frozen, reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    /// <summary>Every journal of the tenant with its lines, in the order this store booked them.</summary>
    public async Task<IReadOnlyList<Journal>> ExportAsync(string tenant, CancellationToken ct) =>
        (await ExportWhereAsync(tenant, "TRUE", _ => { }, ct)).Journals;

    /// <summary>
    /// Up to <paramref name="limit"/> journals of the tenant booked after sequence <paramref name="afterSeq"/>, oldest first, and the last
    /// sequence read (or <paramref name="afterSeq"/> when nothing came back). The sequence is assigned at insert, not at commit, so a journal
    /// whose transaction was still open can commit later below a sequence already read: an online copy closes that gap by comparing ids.
    /// </summary>
    public async Task<JournalBatch> ExportAfterAsync(string tenant, long afterSeq, int limit, CancellationToken ct)
    {
        var batch = await ExportWhereAsync(tenant,
            "j.id IN (SELECT id FROM ledger_journals WHERE tenant_id = @t AND seq > @after ORDER BY seq LIMIT @limit)",
            c =>
            {
                c.Parameters.AddWithValue("after", afterSeq);
                c.Parameters.AddWithValue("limit", limit);
            }, ct);
        return batch with { LastSeq = Math.Max(afterSeq, batch.LastSeq) };
    }

    /// <summary>The journals of the tenant with the given ids, in the order this store booked them.</summary>
    public async Task<IReadOnlyList<Journal>> ExportByIdsAsync(string tenant, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count == 0 ? [] : (await ExportWhereAsync(tenant, "j.id = ANY(@ids)", c => c.Parameters.AddWithValue("ids", ids.ToArray()), ct)).Journals;

    /// <summary>The id of every journal of the tenant, which is all an online copy needs to find what it has not copied yet.</summary>
    public async Task<IReadOnlySet<Guid>> JournalIdsAsync(string tenant, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT id FROM ledger_journals WHERE tenant_id = @t");
        command.Parameters.AddWithValue("t", tenant);
        var ids = new HashSet<Guid>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    private async Task<JournalBatch> ExportWhereAsync(string tenant, string where, Action<NpgsqlCommand> bind, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            SELECT j.id, j.reference, j.currency, j.memo, j.at, p.account, p.amount, j.seq
            FROM ledger_journals j JOIN ledger_postings p ON p.journal_id = j.id
            WHERE j.tenant_id = @t AND {where} ORDER BY j.seq, p.line
            """);
        command.Parameters.AddWithValue("t", tenant);
        bind(command);
        var journals = new List<Journal>();
        Guid? current = null;
        List<Posting> lines = [];
        long lastSeq = 0;
        var head = (Reference: string.Empty, Currency: string.Empty, Memo: string.Empty, At: DateTimeOffset.MinValue);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetGuid(0);
            if (current != id)
            {
                if (current is { } done)
                {
                    journals.Add(new Journal(done, head.Reference, tenant, head.Currency, head.Memo, head.At, lines));
                }

                current = id;
                lines = [];
                head = (reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4));
                lastSeq = reader.GetInt64(7);
            }

            lines.Add(new Posting(reader.GetString(5), reader.GetInt64(6)));
        }

        if (current is { } last)
        {
            journals.Add(new Journal(last, head.Reference, tenant, head.Currency, head.Memo, head.At, lines));
        }

        return new JournalBatch(journals, lastSeq);
    }

    /// <summary>
    /// Books journals copied from another cell, keeping their ids, in one transaction. A journal already here with the same id and lines is
    /// skipped, so a second run adds only what is missing. A journal here that differs, or that holds the same reference under another id,
    /// refuses the whole copy and nothing lands. Balances move by exactly the lines added.
    /// </summary>
    public async Task<Result<int>> ImportAsync(string tenant, IReadOnlyList<Journal> journals, CancellationToken ct)
    {
        var present = (await ExportByIdsAsync(tenant, journals.Select(j => j.Id).ToList(), ct)).ToDictionary(j => j.Id);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var deltas = new Dictionary<string, long>(StringComparer.Ordinal);
        var added = 0;
        try
        {
            foreach (var journal in journals)
            {
                if (journal.TenantId != tenant)
                {
                    return CellErrors.CopyConflict($"journal {journal.Id} belongs to {journal.TenantId}, not {tenant}");
                }

                if (present.TryGetValue(journal.Id, out var existing))
                {
                    if (existing.Reference != journal.Reference || !JournalRules.SameLines(existing, journal))
                    {
                        return CellErrors.CopyConflict($"journal {journal.Id} already exists in the target cell with other lines");
                    }

                    continue;
                }

                await Run(connection, transaction,
                    "INSERT INTO ledger_journals (id, reference, tenant_id, currency, memo, at) VALUES (@id, @ref, @tenant, @ccy, @memo, @at)",
                    ct, ("id", journal.Id), ("ref", journal.Reference), ("tenant", tenant), ("ccy", journal.Currency), ("memo", journal.Memo), ("at", journal.At));
                var line = 0;
                foreach (var posting in journal.Postings)
                {
                    await Run(connection, transaction, "INSERT INTO ledger_postings (journal_id, line, account, amount) VALUES (@j, @l, @a, @m)", ct,
                        ("j", journal.Id), ("l", line++), ("a", posting.Account), ("m", posting.Amount));
                    deltas[posting.Account] = deltas.GetValueOrDefault(posting.Account) + posting.Amount;
                }

                added++;
            }

            foreach (var (account, delta) in deltas.OrderBy(d => d.Key, StringComparer.Ordinal))
            {
                await Run(connection, transaction,
                    "INSERT INTO ledger_balances (account, tenant_id, balance) VALUES (@a, @t, @d) ON CONFLICT (account) DO UPDATE SET balance = ledger_balances.balance + EXCLUDED.balance",
                    ct, ("a", account), ("t", tenant), ("d", delta));
            }

            await transaction.CommitAsync(ct);
            return added;
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.CheckViolation or PostgresErrorCodes.RaiseException
            or PostgresErrorCodes.NumericValueOutOfRange)
        {
            return CellErrors.CopyConflict($"the target cell refused the copy ({ex.SqlState}: {ex.MessageText})");
        }
        catch (OverflowException)
        {
            return CellErrors.CopyConflict("the copied lines would take a balance beyond a 64-bit amount");
        }
    }

    /// <summary>
    /// What the tenant's book adds up to in this store: journal and line counts, the sum and line count per account and currency, the
    /// balance table, the trial balance per currency, and a SHA-256 digest of all of it, so two cells can be compared in one value.
    /// </summary>
    public async Task<CellChecksum> ChecksumAsync(string tenant, CancellationToken ct)
    {
        var lines = new SortedDictionary<string, AccountTotals>(StringComparer.Ordinal);
        await using (var command = dataSource.CreateCommand(
            """
            SELECT p.account, j.currency, SUM(p.amount)::bigint, COUNT(*)
            FROM ledger_postings p JOIN ledger_journals j ON j.id = p.journal_id
            WHERE j.tenant_id = @t GROUP BY p.account, j.currency
            """))
        {
            command.Parameters.AddWithValue("t", tenant);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                lines[$"{reader.GetString(0)}|{reader.GetString(1)}"] = new AccountTotals(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3));
            }
        }

        long journals;
        await using (var count = dataSource.CreateCommand("SELECT COUNT(*) FROM ledger_journals WHERE tenant_id = @t"))
        {
            count.Parameters.AddWithValue("t", tenant);
            journals = (long)(await count.ExecuteScalarAsync(ct))!;
        }

        var balances = new SortedDictionary<string, long>((await BalancesAsync(tenant, ct)).ToDictionary(), StringComparer.Ordinal);
        return CellChecksum.Of(tenant, journals, lines.Values.ToList(), balances);
    }
}

public sealed record JournalBatch(IReadOnlyList<Journal> Journals, long LastSeq);

public sealed record AccountTotals(string Account, string Currency, long Sum, long Lines);

public sealed record CellChecksum(
    string Tenant,
    long Journals,
    long Lines,
    IReadOnlyList<AccountTotals> Accounts,
    IReadOnlyDictionary<string, long> Balances,
    IReadOnlyDictionary<string, long> TrialBalance,
    bool BalancesMatchLines,
    string Digest)
{
    public bool TrialBalanceIsZero => TrialBalance.Values.All(v => v == 0);

    public static CellChecksum Of(string tenant, long journals, IReadOnlyList<AccountTotals> accounts, IReadOnlyDictionary<string, long> balances)
    {
        var sums = new SortedDictionary<string, Int128>(StringComparer.Ordinal);
        foreach (var (account, balance) in balances)
        {
            var currency = account.Split(':') is [_, _, _, var c] ? c : "?";
            sums[currency] = sums.GetValueOrDefault(currency) + balance;
        }

        var trial = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var (currency, sum) in sums)
        {
            trial[currency] = (long)Int128.Clamp(sum, long.MinValue, long.MaxValue);
        }

        var fromLines = accounts.GroupBy(a => a.Account).ToDictionary(g => g.Key, g => g.Sum(a => a.Sum), StringComparer.Ordinal);
        var match = fromLines.Keys.Union(balances.Keys).All(a => fromLines.GetValueOrDefault(a) == balances.GetValueOrDefault(a));

        var canonical = new StringBuilder();
        canonical.Append(CultureInfo.InvariantCulture, $"tenant={tenant};journals={journals};lines={accounts.Sum(a => a.Lines)}\n");
        foreach (var a in accounts.OrderBy(a => a.Account, StringComparer.Ordinal).ThenBy(a => a.Currency, StringComparer.Ordinal))
        {
            canonical.Append(CultureInfo.InvariantCulture, $"line {a.Account} {a.Currency} {a.Sum} {a.Lines}\n");
        }

        foreach (var (account, balance) in balances.Where(b => b.Value != 0).OrderBy(b => b.Key, StringComparer.Ordinal))
        {
            canonical.Append(CultureInfo.InvariantCulture, $"balance {account} {balance}\n");
        }

        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
        return new CellChecksum(tenant, journals, accounts.Sum(a => a.Lines), accounts, balances, trial, match, digest);
    }
}
