using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// The book in Postgres. Three guarantees live in the database itself, so a bug in the service cannot break them:
/// journals and postings refuse UPDATE and DELETE (and none of the three book tables can be truncated), a deferred trigger refuses a journal
/// whose lines do not add up to zero, and a check constraint refuses a negative balance on a wallet, hold, deposit or merchant account.
/// Both trigger functions run with a fixed search_path that puts pg_temp last, so a session cannot hand the balance check a temporary table
/// of its own named ledger_postings. ledger_accepted_journals holds the unbalanced journals the owner accepted after an incident (see
/// <see cref="LedgerBookRepair"/>); the service only reads it.
/// See <see cref="LedgerMigration"/> for the role split that keeps the service itself from changing those rules.
/// A fence row per tenant (see <see cref="FreezeAsync"/>) makes the store itself refuse the tenant's writes while it moves between cells.
/// With <paramref name="recordsIdempotency"/>, a journal posted while a request holds an Idempotency-Key reservation is added to that key in
/// the journal's own transaction (see <see cref="PostgresLedgerIdempotencyStore"/>), and refused when the reservation is no longer the request's.
/// Every call of <see cref="IJournalStore"/> and of the book check runs in a transaction that names its tenant (see <see cref="LedgerTenantSession"/>),
/// and a post adds its tenant to ledger_tenants, the registry the daily book check walks when row level security hides every tenant but the
/// current one. The cell move calls (export, import, journal ids, the fence, and the journal and line counts of the checksum) do not name one: cells create their own schema and
/// never turn row level security on, and on a book where it is on they would read nothing and must not be used.
/// </summary>
public sealed partial class PostgresJournalStore(NpgsqlDataSource dataSource, bool recordsIdempotency = false) : IJournalStore, IJournalCatalog
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS ledger_journals (
            id uuid PRIMARY KEY,
            reference text NOT NULL,
            tenant_id text NOT NULL,
            currency char(3) NOT NULL,
            memo text NOT NULL,
            at timestamptz NOT NULL,
            seq bigserial NOT NULL,
            UNIQUE (tenant_id, reference));
        CREATE TABLE IF NOT EXISTS ledger_postings (
            journal_id uuid NOT NULL REFERENCES ledger_journals (id),
            line int NOT NULL,
            account text NOT NULL,
            amount bigint NOT NULL CHECK (amount <> 0),
            PRIMARY KEY (journal_id, line));
        CREATE INDEX IF NOT EXISTS ix_ledger_postings_account ON ledger_postings (account);
        CREATE TABLE IF NOT EXISTS ledger_balances (
            account text PRIMARY KEY,
            tenant_id text NOT NULL,
            balance bigint NOT NULL,
            CONSTRAINT ledger_balance_never_negative CHECK (balance >= 0 OR account !~ '^[^:]+:(wallet|hold|deposit|merchant):'));
        CREATE TABLE IF NOT EXISTS ledger_tenant_fences (
            tenant_id text PRIMARY KEY,
            state text NOT NULL CHECK (state IN ('frozen', 'moved')),
            moved_to text,
            at timestamptz NOT NULL DEFAULT now());
        CREATE TABLE IF NOT EXISTS ledger_tenants (
            tenant_id text PRIMARY KEY,
            at timestamptz NOT NULL DEFAULT now());
        CREATE OR REPLACE FUNCTION ledger_forbid_change() RETURNS trigger AS $$
        BEGIN RAISE EXCEPTION 'the ledger is append-only'; END $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION ledger_check_balanced() RETURNS trigger AS $$
        BEGIN
            IF (SELECT COALESCE(SUM(amount), 0) FROM ledger_postings WHERE journal_id = NEW.journal_id) <> 0 THEN
                RAISE EXCEPTION 'journal % does not add up to zero', NEW.journal_id;
            END IF;
            RETURN NULL;
        END $$ LANGUAGE plpgsql;
        DO $$ BEGIN
            EXECUTE format('ALTER FUNCTION ledger_forbid_change() SET search_path = pg_catalog, %I, pg_temp', current_schema());
            EXECUTE format('ALTER FUNCTION ledger_check_balanced() SET search_path = pg_catalog, %I, pg_temp', current_schema());
        END $$;
        CREATE TABLE IF NOT EXISTS ledger_accepted_journals (
            journal_id uuid PRIMARY KEY,
            total numeric NOT NULL,
            lines int NOT NULL,
            fingerprint text NOT NULL,
            reason text NOT NULL CHECK (btrim(reason) <> ''),
            accepted_by text NOT NULL,
            at timestamptz NOT NULL);
        DO $$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'ledger_journals_append_only' AND tgrelid = 'ledger_journals'::regclass) THEN
                CREATE TRIGGER ledger_journals_append_only BEFORE UPDATE OR DELETE ON ledger_journals FOR EACH ROW EXECUTE FUNCTION ledger_forbid_change();
                CREATE TRIGGER ledger_postings_append_only BEFORE UPDATE OR DELETE ON ledger_postings FOR EACH ROW EXECUTE FUNCTION ledger_forbid_change();
                CREATE CONSTRAINT TRIGGER ledger_postings_balanced AFTER INSERT ON ledger_postings DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION ledger_check_balanced();
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'ledger_journals_no_truncate' AND tgrelid = 'ledger_journals'::regclass) THEN
                CREATE TRIGGER ledger_journals_no_truncate BEFORE TRUNCATE ON ledger_journals FOR EACH STATEMENT EXECUTE FUNCTION ledger_forbid_change();
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'ledger_postings_no_truncate' AND tgrelid = 'ledger_postings'::regclass) THEN
                CREATE TRIGGER ledger_postings_no_truncate BEFORE TRUNCATE ON ledger_postings FOR EACH STATEMENT EXECUTE FUNCTION ledger_forbid_change();
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'ledger_balances_no_truncate' AND tgrelid = 'ledger_balances'::regclass) THEN
                CREATE TRIGGER ledger_balances_no_truncate BEFORE TRUNCATE ON ledger_balances FOR EACH STATEMENT EXECUTE FUNCTION ledger_forbid_change();
            END IF;
        END $$;
        """;

    private const int SchemaLockClass = 7302;

    /// <summary>The request's Idempotency-Key reservation ran out and another request took the key over; that request moves the money.</summary>
    public static readonly Error ReservationLost = Error.Conflict(
        "idempotency.in_progress", "A request with this Idempotency-Key is still being processed. Repeat it with the same key after the time in Retry-After.") with { RetryAfter = TimeSpan.FromSeconds(1) };

    /// <summary>Runs the schema under a transaction-wide advisory lock, so replicas starting together do not race on the same DDL and fail with "tuple concurrently updated".</summary>
    public static async Task EnsureAsync(NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@c, 0)", connection, transaction))
        {
            lockCommand.Parameters.AddWithValue("c", SchemaLockClass);
            await lockCommand.ExecuteNonQueryAsync(ct);
        }

        await using (var command = new NpgsqlCommand(Schema, connection, transaction))
        {
            await command.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    public async Task<Result<PostOutcome>> PostAsync(Journal journal, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await LedgerTenantSession.BeginAsync(connection, journal.TenantId, ct);

        if (await FenceInsideAsync(connection, transaction, journal.TenantId, ct) is { } fenced)
        {
            await transaction.RollbackAsync(ct);
            return fenced;
        }

        var inserted = await Run(connection, transaction,
            "INSERT INTO ledger_journals (id, reference, tenant_id, currency, memo, at) VALUES (@id, @ref, @tenant, @ccy, @memo, @at) ON CONFLICT (tenant_id, reference) DO NOTHING",
            ct, ("id", journal.Id), ("ref", journal.Reference), ("tenant", journal.TenantId), ("ccy", journal.Currency), ("memo", journal.Memo), ("at", journal.At));
        if (inserted == 0)
        {
            await transaction.RollbackAsync(ct);
            await connection.CloseAsync();
            var existing = await ByReferenceAsync(journal.TenantId, journal.Reference, ct);
            return existing is not null && JournalRules.SameLines(existing, journal) ? PostOutcome.Duplicate : LedgerErrors.ReferenceReused;
        }

        await Run(connection, transaction, "INSERT INTO ledger_tenants (tenant_id) VALUES (@t) ON CONFLICT (tenant_id) DO NOTHING", ct, ("t", journal.TenantId));

        if (recordsIdempotency && LedgerIdempotencyContext.Current is ({ } owner, var token)
            && !await PostgresLedgerIdempotencyStore.RecordJournalAsync(connection, transaction, owner, token, journal.Reference, ct))
        {
            await transaction.RollbackAsync(ct);
            return ReservationLost;
        }

        var accounts = journal.Postings.Select(p => p.Account).Distinct().Order(StringComparer.Ordinal).ToList();
        foreach (var account in accounts)
        {
            await Run(connection, transaction, "INSERT INTO ledger_balances (account, tenant_id, balance) VALUES (@a, @t, 0) ON CONFLICT (account) DO NOTHING", ct, ("a", account), ("t", journal.TenantId));
        }

        var current = new Dictionary<string, long>();
        foreach (var account in accounts)
        {
            await using var read = new NpgsqlCommand("SELECT balance FROM ledger_balances WHERE account = @a FOR UPDATE", connection, transaction);
            read.Parameters.AddWithValue("a", account);
            current[account] = (long)(await read.ExecuteScalarAsync(ct))!;
        }

        var after = JournalRules.Apply(journal, a => current.GetValueOrDefault(a));
        if (after.IsFailure)
        {
            await transaction.RollbackAsync(ct);
            return after.Error;
        }

        var line = 0;
        foreach (var posting in journal.Postings)
        {
            await Run(connection, transaction, "INSERT INTO ledger_postings (journal_id, line, account, amount) VALUES (@j, @l, @a, @m)", ct,
                ("j", journal.Id), ("l", line++), ("a", posting.Account), ("m", posting.Amount));
        }

        foreach (var (account, balance) in after.Value)
        {
            await Run(connection, transaction, "UPDATE ledger_balances SET balance = @b WHERE account = @a", ct, ("b", balance), ("a", account));
        }

        await transaction.CommitAsync(ct);
        return PostOutcome.Posted;
    }

    public Task<long> BalanceAsync(string account, CancellationToken ct) =>
        LedgerTenantSession.RunAsync(dataSource, LedgerTenantSession.OfAccount(account), async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand("SELECT COALESCE((SELECT balance FROM ledger_balances WHERE account = @a), 0)", connection, transaction);
            command.Parameters.AddWithValue("a", account);
            return (long)(await command.ExecuteScalarAsync(ct))!;
        }, ct);

    public Task<IReadOnlyList<Journal>> JournalsAsync(string account, CancellationToken ct) =>
        LedgerTenantSession.RunAsync<IReadOnlyList<Journal>>(dataSource, LedgerTenantSession.OfAccount(account), async (connection, transaction) =>
        {
            var ids = new List<Guid>();
            await using (var command = new NpgsqlCommand(
                "SELECT id FROM ledger_journals WHERE id IN (SELECT journal_id FROM ledger_postings WHERE account = @a) ORDER BY seq", connection, transaction))
            {
                command.Parameters.AddWithValue("a", account);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    ids.Add(reader.GetGuid(0));
                }
            }

            var journals = new List<Journal>();
            foreach (var id in ids)
            {
                journals.Add((await LoadAsync(connection, transaction, "id = @v", id, ct))!);
            }

            return journals;
        }, ct);

    public Task<IReadOnlyDictionary<string, long>> BalancesAsync(string tenantId, CancellationToken ct) =>
        SumsAsync(tenantId, "SELECT account, balance FROM ledger_balances WHERE tenant_id = @t", ct);

    /// <summary>Recomputes every balance of a tenant from the postings alone. A healthy book gives exactly what the balance table says.</summary>
    public Task<IReadOnlyDictionary<string, long>> BalancesFromPostingsAsync(string tenantId, CancellationToken ct) =>
        SumsAsync(tenantId, "SELECT p.account, SUM(p.amount) FROM ledger_postings p JOIN ledger_journals j ON j.id = p.journal_id WHERE j.tenant_id = @t GROUP BY p.account", ct);

    /// <summary>One query for the journals and their lines. The prefix is matched as text, so a reference holding % or _ is not a pattern.</summary>
    public Task<IReadOnlyList<Journal>> ByPrefixAsync(string tenantId, string prefix, CancellationToken ct) =>
        LedgerTenantSession.RunAsync<IReadOnlyList<Journal>>(dataSource, tenantId, async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT j.id, j.reference, j.tenant_id, j.currency, j.memo, j.at, p.account, p.amount
                  FROM ledger_journals j JOIN ledger_postings p ON p.journal_id = j.id
                 WHERE j.tenant_id = @t AND left(j.reference, length(@p)) = @p
                 ORDER BY j.seq, p.line
                """, connection, transaction);
            command.Parameters.AddWithValue("t", tenantId);
            command.Parameters.AddWithValue("p", prefix);
            var journals = new List<Journal>();
            List<Posting> lines = [];
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetGuid(0);
                if (journals.Count == 0 || journals[^1].Id != id)
                {
                    lines = [];
                    journals.Add(new Journal(id, reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5), lines));
                }

                lines.Add(new Posting(reader.GetString(6), reader.GetInt64(7)));
            }

            return journals;
        }, ct);

    public Task<Journal?> ByReferenceAsync(string tenantId, string reference, CancellationToken ct) =>
        LedgerTenantSession.RunAsync(dataSource, tenantId,
            (connection, transaction) => LoadAsync(connection, transaction, "tenant_id = @t AND reference = @v", reference, ct, ("t", tenantId)), ct);

    private Task<IReadOnlyDictionary<string, long>> SumsAsync(string tenantId, string sql, CancellationToken ct) =>
        LedgerTenantSession.RunAsync<IReadOnlyDictionary<string, long>>(dataSource, tenantId, async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("t", tenantId);
            var result = new Dictionary<string, long>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                result[reader.GetString(0)] = reader.GetInt64(1);
            }

            return result;
        }, ct);

    private static async Task<Journal?> LoadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string where, object value, CancellationToken ct, params (string, object)[] extra)
    {
        Guid id;
        string reference, tenant, currency, memo;
        DateTimeOffset at;
        await using (var command = new NpgsqlCommand($"SELECT id, reference, tenant_id, currency, memo, at FROM ledger_journals WHERE {where}", connection, transaction))
        {
            command.Parameters.AddWithValue("v", value);
            foreach (var (name, v) in extra)
            {
                command.Parameters.AddWithValue(name, v);
            }

            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }

            (id, reference, tenant, currency, memo, at) = (reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5));
        }

        await using var lines = new NpgsqlCommand("SELECT account, amount FROM ledger_postings WHERE journal_id = @j ORDER BY line", connection, transaction);
        lines.Parameters.AddWithValue("j", id);
        var postings = new List<Posting>();
        await using var rows = await lines.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            postings.Add(new Posting(rows.GetString(0), rows.GetInt64(1)));
        }

        return new Journal(id, reference, tenant, currency, memo, at, postings);
    }

    private static async Task<int> Run(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteNonQueryAsync(ct);
    }
}
