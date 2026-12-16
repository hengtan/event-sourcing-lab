using Npgsql;

namespace Lab.Ledger.Infrastructure;

/// <summary>The role the Ledger service connects as, taken from its own connection string. The password is only ever sent to Postgres.</summary>
public sealed record LedgerAppRole(string Name, string? Password)
{
    public static LedgerAppRole From(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        return string.IsNullOrWhiteSpace(builder.Username)
            ? throw new InvalidOperationException("Postgres:ConnectionString names no user, so there is no application role to grant.")
            : new LedgerAppRole(builder.Username, string.IsNullOrEmpty(builder.Password) ? null : builder.Password);
    }
}

public sealed record LedgerMigrationResult(string Owner, string AppRole, bool RoleCreated, IReadOnlyList<string> Violations)
{
    public bool Succeeded => Violations.Count == 0;
}

/// <summary>
/// Splits the ledger's Postgres access in two. The migration owner, the identity this runs as, creates and owns the tables, the triggers that
/// keep the book append-only and the functions behind them. The application role gets only what the service uses: it can append journals and
/// postings and read them, move a balance, and keep its own ops items, fund hold schedule and idempotency keys, but it cannot change or delete
/// a line, truncate a table, touch a trigger or create anything. Everything runs in one transaction, so a failed run changes nothing, and running
/// it again converges to the same grants: every privilege is revoked and granted again, and the role's attributes and password are set again
/// from the configuration. The schema statements are the same ones the service runs on startup when it owns its tables, so an existing book
/// keeps its rows. The owner must own the ledger tables (or be a superuser) and be allowed to create roles.
/// </summary>
public static class LedgerMigration
{
    /// <summary>Every table the service touches and the privileges the application role holds on it. Nothing else is granted.</summary>
    public static readonly IReadOnlyList<(string Table, string Privileges)> Grants =
    [
        ("ledger_journals", "SELECT, INSERT"),
        ("ledger_postings", "SELECT, INSERT"),
        ("ledger_balances", "SELECT, INSERT, UPDATE (balance)"),
        ("ledger_tenant_fences", "SELECT"),
        ("ledger_ops_items", "SELECT, INSERT, UPDATE"),
        ("ledger_fund_hold_due", "SELECT, INSERT, UPDATE"),
        ("ledger_idempotency", "SELECT, INSERT, UPDATE, DELETE"),
    ];

    private const int SchemaLockClass = 7302;

    /// <summary>
    /// Creates the role with LOGIN and nothing else, or takes away from an existing one whatever it should not have. Only the attributes that
    /// are wrong are changed, because naming SUPERUSER, REPLICATION or BYPASSRLS at all needs a superuser.
    /// </summary>
    private const string EnsureRole = """
        DO $$
        DECLARE
            app text := current_setting('lab.ledger_app_role');
            secret text := current_setting('lab.ledger_app_password');
            r record;
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = app) THEN
                BEGIN
                    EXECUTE format('CREATE ROLE %I LOGIN', app);
                EXCEPTION WHEN duplicate_object THEN NULL;
                END;
            END IF;
            SELECT rolcanlogin, rolcreatedb, rolcreaterole, rolreplication, rolbypassrls INTO r FROM pg_roles WHERE rolname = app;
            IF NOT r.rolcanlogin THEN EXECUTE format('ALTER ROLE %I LOGIN', app); END IF;
            IF r.rolcreatedb THEN EXECUTE format('ALTER ROLE %I NOCREATEDB', app); END IF;
            IF r.rolcreaterole THEN EXECUTE format('ALTER ROLE %I NOCREATEROLE', app); END IF;
            IF r.rolreplication THEN EXECUTE format('ALTER ROLE %I NOREPLICATION', app); END IF;
            IF r.rolbypassrls THEN EXECUTE format('ALTER ROLE %I NOBYPASSRLS', app); END IF;
            IF secret <> '' THEN
                EXECUTE format('ALTER ROLE %I PASSWORD %L', app, secret);
            END IF;
        END $$;
        """;

    public static async Task<LedgerMigrationResult> ApplyAsync(NpgsqlDataSource owner, LedgerAppRole app, CancellationToken ct)
    {
        await using var connection = await owner.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        foreach (var lockId in new[] { 0, 1 })
        {
            await ExecuteAsync(connection, transaction, "SELECT pg_advisory_xact_lock(@c, @i)", ct, ("c", SchemaLockClass), ("i", lockId));
        }

        string ownerName;
        bool? appIsSuperuser;
        await using (var who = new NpgsqlCommand("SELECT current_user::text, (SELECT rolsuper FROM pg_roles WHERE rolname = @app)", connection, transaction))
        {
            who.Parameters.AddWithValue("app", app.Name);
            await using var reader = await who.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            ownerName = reader.GetString(0);
            appIsSuperuser = reader.IsDBNull(1) ? null : reader.GetBoolean(1);
        }

        if (string.Equals(ownerName, app.Name, StringComparison.Ordinal))
        {
            await transaction.RollbackAsync(ct);
            return new LedgerMigrationResult(ownerName, app.Name, false,
                [$"the application role {app.Name} is the migration owner itself; give the service its own role in Postgres:ConnectionString"]);
        }

        if (appIsSuperuser == true)
        {
            await transaction.RollbackAsync(ct);
            return new LedgerMigrationResult(ownerName, app.Name, false,
                [$"{app.Name} is an existing superuser; the migration never demotes a role it did not create, so pick another name for the service"]);
        }

        foreach (var schema in new[] { PostgresJournalStore.Schema, PostgresOpsStore.Schema, PostgresFundHoldSchedule.Schema, PostgresLedgerIdempotencyStore.Schema })
        {
            await ExecuteAsync(connection, transaction, schema, ct);
        }

        await ExecuteAsync(connection, transaction, "SELECT set_config('lab.ledger_app_role', @role, true), set_config('lab.ledger_app_password', @secret, true)", ct,
            ("role", app.Name), ("secret", app.Password ?? string.Empty));
        await ExecuteAsync(connection, transaction, EnsureRole, ct);

        var role = QuoteIdentifier(app.Name);
        foreach (var (table, privileges) in Grants)
        {
            await ExecuteAsync(connection, transaction, $"REVOKE ALL ON {table} FROM {role}", ct);
            await ExecuteAsync(connection, transaction, $"GRANT {privileges} ON {table} TO {role}", ct);
        }

        await ExecuteAsync(connection, transaction, $"""
            DO $$ BEGIN
                EXECUTE format('REVOKE ALL ON SEQUENCE %s FROM %I', pg_get_serial_sequence('ledger_journals', 'seq'), current_setting('lab.ledger_app_role'));
                EXECUTE format('GRANT USAGE ON SEQUENCE %s TO %I', pg_get_serial_sequence('ledger_journals', 'seq'), current_setting('lab.ledger_app_role'));
                EXECUTE format('GRANT USAGE ON SCHEMA %I TO %I', current_schema(), current_setting('lab.ledger_app_role'));
            END $$;
            """, ct);

        var violations = await LedgerPrivileges.ViolationsAsync(connection, transaction, app.Name, ct);
        if (violations.Count > 0)
        {
            await transaction.RollbackAsync(ct);
            return new LedgerMigrationResult(ownerName, app.Name, false, violations);
        }

        await transaction.CommitAsync(ct);
        return new LedgerMigrationResult(ownerName, app.Name, appIsSuperuser is null, []);
    }

    private static string QuoteIdentifier(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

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

/// <summary>
/// What the application role must not be able to do to the book, read from the catalog instead of assumed. The migration runs it before it
/// commits, and a service whose schema is migrated runs it for its own role before it serves anything, so a deployment that hands the service
/// the owner's credentials, a superuser or an extra grant fails at startup instead of running with them.
/// </summary>
public static class LedgerPrivileges
{
    private static readonly string[] Tables = [.. LedgerMigration.Grants.Select(g => g.Table)];

    private const string TableSql = """
        SELECT t.name, c.oid IS NOT NULL,
               COALESCE(pg_has_role(@role, c.relowner, 'USAGE'), false),
               COALESCE(has_table_privilege(@role, c.oid, 'TRUNCATE'), false),
               COALESCE(has_table_privilege(@role, c.oid, 'TRIGGER'), false),
               COALESCE(has_table_privilege(@role, c.oid, 'DELETE'), false),
               COALESCE(has_any_column_privilege(@role, c.oid, 'UPDATE'), false),
               CASE WHEN c.oid IS NOT NULL AND t.name = 'ledger_balances'
                    THEN has_column_privilege(@role, c.oid, 'account', 'UPDATE') OR has_column_privilege(@role, c.oid, 'tenant_id', 'UPDATE')
                    ELSE false END
          FROM unnest(@tables) AS t(name) LEFT JOIN pg_class c ON c.oid = to_regclass(t.name)
        """;

    private const string RoleSql = """
        SELECT r.rolsuper, r.rolbypassrls,
               has_schema_privilege(r.rolname, current_schema(), 'CREATE'),
               has_database_privilege(r.rolname, current_database(), 'CREATE'),
               current_schema()::text
          FROM pg_roles r WHERE r.rolname = @role
        """;

    public static async Task<IReadOnlyList<string>> ViolationsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string role, CancellationToken ct)
    {
        var violations = new List<string>();
        await using (var command = new NpgsqlCommand(RoleSql, connection, transaction))
        {
            command.Parameters.AddWithValue("role", role);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return [$"the role {role} does not exist; run the ledger migration first"];
            }

            if (reader.GetBoolean(0))
            {
                violations.Add($"{role} is a superuser, so no grant or trigger binds it");
            }

            if (reader.GetBoolean(1))
            {
                violations.Add($"{role} bypasses row level security");
            }

            if (reader.GetBoolean(2))
            {
                violations.Add($"{role} can create objects in schema {reader.GetString(4)}");
            }

            if (reader.GetBoolean(3))
            {
                violations.Add($"{role} can create schemas in this database");
            }
        }

        await using (var command = new NpgsqlCommand(TableSql, connection, transaction))
        {
            command.Parameters.AddWithValue("role", role);
            command.Parameters.AddWithValue("tables", Tables);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var table = reader.GetString(0);
                if (!reader.GetBoolean(1))
                {
                    violations.Add($"{table} does not exist; run the ledger migration first");
                    continue;
                }

                var book = table is "ledger_journals" or "ledger_postings";
                AddIf(violations, reader.GetBoolean(2), $"{role} owns {table}, so it could alter the table and drop or disable its triggers");
                AddIf(violations, reader.GetBoolean(3), $"{role} can TRUNCATE {table}");
                AddIf(violations, reader.GetBoolean(4), $"{role} can create triggers on {table}");
                AddIf(violations, (book || table == "ledger_balances") && reader.GetBoolean(5), $"{role} can DELETE from {table}");
                AddIf(violations, book && reader.GetBoolean(6), $"{role} can UPDATE {table}");
                AddIf(violations, reader.GetBoolean(7), $"{role} can UPDATE the account or the tenant of a row in {table}");
            }
        }

        return violations;
    }

    private static void AddIf(List<string> violations, bool condition, string violation)
    {
        if (condition)
        {
            violations.Add(violation);
        }
    }
}
