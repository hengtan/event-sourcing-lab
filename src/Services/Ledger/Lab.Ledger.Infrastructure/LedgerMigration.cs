using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// The role the Ledger service connects as, taken from its own connection string. The migration never sends the password itself: it sends
/// the SCRAM-SHA-256 verifier made from it, so not even a server that logs every statement and its parameters records the password.
/// </summary>
public sealed record LedgerAppRole(string Name, string? Password)
{
    private const int ScramIterations = 4096;

    /// <summary>
    /// The verifier Postgres stores for a SCRAM-SHA-256 password (RFC 5802 and 7677), which it accepts in ALTER ROLE ... PASSWORD as it is.
    /// Postgres prepares a password with SASLprep before hashing it, and that is the identity only for printable ASCII, so any other password
    /// is refused rather than stored as a verifier no login would ever match.
    /// </summary>
    public static string ScramVerifier(string password, byte[] salt)
    {
        if (password.Length == 0 || password.Any(c => c is < ' ' or > '~'))
        {
            throw new ArgumentException("The service role's password must be printable ASCII.", nameof(password));
        }

        var salted = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, ScramIterations, HashAlgorithmName.SHA256, 32);
        var storedKey = SHA256.HashData(HMACSHA256.HashData(salted, "Client Key"u8));
        var serverKey = HMACSHA256.HashData(salted, "Server Key"u8);
        return $"SCRAM-SHA-256${ScramIterations}:{Convert.ToBase64String(salt)}${Convert.ToBase64String(storedKey)}:{Convert.ToBase64String(serverKey)}";
    }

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
/// a line, truncate a table, touch a trigger or create anything, not even a temporary table: TEMPORARY on the database is revoked from PUBLIC
/// and from the role, and every role the application role is a member of is revoked. Everything runs in one transaction, so a failed run
/// changes nothing, and running it again converges to the same grants: every privilege is revoked and granted again, and the role's attributes,
/// memberships and password are set again from the configuration. The schema statements are the same ones the service runs on startup when it
/// owns its tables, so an existing book keeps its rows. The owner must own the ledger tables and the database (or be a superuser) and be allowed
/// to create roles; whatever it cannot take away shows up in <see cref="LedgerPrivileges"/> and the run is refused.
/// After the schema it turns on the row level security of <see cref="LedgerRowSecurity"/>, so the role sees and writes only the rows of the
/// tenant its transaction names, and fills the tenant registry the daily book check walks from the rows already there.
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
        ("ledger_accepted_journals", "SELECT"),
        ("ledger_tenants", "SELECT, INSERT"),
    ];

    private const int SchemaLockClass = 7302;

    /// <summary>
    /// Creates the role with LOGIN and nothing else, or takes away from an existing one whatever it should not have. Only the attributes that
    /// are wrong are changed, because naming SUPERUSER, REPLICATION or BYPASSRLS at all needs a superuser. Every role the application role is
    /// a member of is revoked, under the grantor that granted it, because a membership hands over the other role's privileges through SET ROLE
    /// even when the role is NOINHERIT. A membership the owner may not revoke stays, and <see cref="LedgerPrivileges"/> then refuses the run.
    /// </summary>
    private const string EnsureRole = """
        DO $$
        DECLARE
            app text := current_setting('lab.ledger_app_role');
            verifier text := current_setting('lab.ledger_app_verifier');
            r record;
            m record;
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = app) THEN
                BEGIN
                    EXECUTE format('CREATE ROLE %I LOGIN', app);
                EXCEPTION WHEN duplicate_object THEN NULL;
                END;
            END IF;
            SELECT rolcanlogin, rolcreatedb, rolcreaterole, rolreplication, rolbypassrls, rolinherit INTO r FROM pg_roles WHERE rolname = app;
            IF NOT r.rolcanlogin THEN EXECUTE format('ALTER ROLE %I LOGIN', app); END IF;
            IF NOT r.rolinherit THEN EXECUTE format('ALTER ROLE %I INHERIT', app); END IF;
            IF r.rolcreatedb THEN EXECUTE format('ALTER ROLE %I NOCREATEDB', app); END IF;
            IF r.rolcreaterole THEN EXECUTE format('ALTER ROLE %I NOCREATEROLE', app); END IF;
            IF r.rolreplication THEN EXECUTE format('ALTER ROLE %I NOREPLICATION', app); END IF;
            IF r.rolbypassrls THEN EXECUTE format('ALTER ROLE %I NOBYPASSRLS', app); END IF;
            IF verifier <> '' THEN
                EXECUTE format('ALTER ROLE %I PASSWORD %L', app, verifier);
            END IF;
            FOR m IN
                SELECT granted.rolname AS granted, grantor.rolname AS grantor
                  FROM pg_auth_members a
                  JOIN pg_roles member ON member.oid = a.member
                  JOIN pg_roles granted ON granted.oid = a.roleid
                  JOIN pg_roles grantor ON grantor.oid = a.grantor
                 WHERE member.rolname = app
            LOOP
                BEGIN
                    EXECUTE format('REVOKE %I FROM %I GRANTED BY %I CASCADE', m.granted, app, m.grantor);
                EXCEPTION WHEN insufficient_privilege THEN NULL;
                END;
            END LOOP;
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

        foreach (var schema in new[] { LedgerRowSecurity.Lift, PostgresJournalStore.Schema, PostgresOpsStore.Schema, PostgresFundHoldSchedule.Schema, PostgresLedgerIdempotencyStore.Schema, LedgerRowSecurity.Schema })
        {
            await ExecuteAsync(connection, transaction, schema, ct);
        }

        var verifier = app.Password is null ? string.Empty : LedgerAppRole.ScramVerifier(app.Password, RandomNumberGenerator.GetBytes(16));
        await ExecuteAsync(connection, transaction, "SELECT set_config('lab.ledger_app_role', @role, true), set_config('lab.ledger_app_verifier', @verifier, true)", ct,
            ("role", app.Name), ("verifier", verifier));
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
                EXECUTE format('REVOKE TEMPORARY ON DATABASE %I FROM PUBLIC', current_database());
                EXECUTE format('REVOKE TEMPORARY ON DATABASE %I FROM %I', current_database(), current_setting('lab.ledger_app_role'));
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
/// the owner's credentials, a superuser, a membership in another role or an extra grant fails at startup instead of running with them.
/// Every table privilege the role holds is compared with <see cref="LedgerMigration.Grants"/>, whoever granted it, so a grant the migration
/// could not revoke is refused instead of ignored.
/// </summary>
public static class LedgerPrivileges
{
    private static readonly string[] Tables = [.. LedgerMigration.Grants.Select(g => g.Table)];

    private static readonly string[] Allowed = [.. LedgerMigration.Grants.Select(g => string.Join(',', g.Privileges.Split(',').Select(p => p.Trim().Split(' ')[0])))];

    private const string TableSql = """
        SELECT t.name, c.oid IS NOT NULL,
               COALESCE(pg_has_role(@role, c.relowner, 'USAGE'), false),
               CASE WHEN c.oid IS NOT NULL AND t.name = 'ledger_balances'
                    THEN has_column_privilege(@role, c.oid, 'account', 'UPDATE') OR has_column_privilege(@role, c.oid, 'tenant_id', 'UPDATE')
                    ELSE false END,
               COALESCE((SELECT array_agg(p.name ORDER BY p.name)
                           FROM unnest(ARRAY['SELECT', 'INSERT', 'UPDATE', 'DELETE', 'TRUNCATE', 'REFERENCES', 'TRIGGER']) AS p(name)
                          WHERE c.oid IS NOT NULL
                            AND NOT p.name = ANY (string_to_array(t.allowed, ','))
                            AND CASE WHEN p.name IN ('SELECT', 'INSERT', 'UPDATE', 'REFERENCES')
                                     THEN has_any_column_privilege(@role, c.oid, p.name)
                                     ELSE has_table_privilege(@role, c.oid, p.name) END), '{}')
          FROM unnest(@tables, @allowed) AS t(name, allowed) LEFT JOIN pg_class c ON c.oid = to_regclass(t.name)
        """;

    private const string RoleSql = """
        SELECT r.rolsuper, r.rolbypassrls,
               has_schema_privilege(r.rolname, current_schema(), 'CREATE'),
               has_database_privilege(r.rolname, current_database(), 'CREATE'),
               current_schema()::text,
               has_database_privilege(r.rolname, current_database(), 'TEMPORARY'),
               COALESCE((SELECT array_agg(g.rolname::text ORDER BY g.rolname)
                           FROM pg_auth_members a JOIN pg_roles g ON g.oid = a.roleid
                          WHERE a.member = r.oid), '{}')
          FROM pg_roles r WHERE r.rolname = @role
        """;

    /// <summary>Each table of <see cref="LedgerRowSecurity.Tables"/> with whether row level security is on, whether it is forced, and the isolation policy's expressions.</summary>
    private const string RowSecuritySql = """
        SELECT t.name, c.oid IS NOT NULL, COALESCE(c.relrowsecurity, false), COALESCE(c.relforcerowsecurity, false),
               (SELECT count(*) FROM pg_policy p WHERE p.polrelid = c.oid)::int,
               (SELECT pg_get_expr(p.polqual, p.polrelid) FROM pg_policy p WHERE p.polrelid = c.oid AND p.polname = @policy AND p.polcmd = '*' AND p.polpermissive AND p.polroles = '{0}'),
               (SELECT pg_get_expr(p.polwithcheck, p.polrelid) FROM pg_policy p WHERE p.polrelid = c.oid AND p.polname = @policy AND p.polcmd = '*' AND p.polpermissive AND p.polroles = '{0}')
          FROM unnest(@tables) AS t(name) LEFT JOIN pg_class c ON c.oid = to_regclass(t.name)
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

            AddIf(violations, reader.GetBoolean(0), $"{role} is a superuser, so no grant or trigger binds it");
            AddIf(violations, reader.GetBoolean(1), $"{role} bypasses row level security");
            AddIf(violations, reader.GetBoolean(2), $"{role} can create objects in schema {reader.GetString(4)}");
            AddIf(violations, reader.GetBoolean(3), $"{role} can create schemas in this database");
            AddIf(violations, reader.GetBoolean(5), $"{role} can create temporary tables, which could stand in for a ledger table in a function that does not pin its search_path");
            foreach (var granted in reader.GetFieldValue<string[]>(6))
            {
                violations.Add($"{role} is a member of {granted}, so SET ROLE {granted} hands it that role's privileges");
            }
        }

        await using (var command = new NpgsqlCommand(TableSql, connection, transaction))
        {
            command.Parameters.AddWithValue("role", role);
            command.Parameters.AddWithValue("tables", Tables);
            command.Parameters.AddWithValue("allowed", Allowed);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var table = reader.GetString(0);
                if (!reader.GetBoolean(1))
                {
                    violations.Add($"{table} does not exist; run the ledger migration first");
                    continue;
                }

                AddIf(violations, reader.GetBoolean(2), $"{role} owns {table}, so it could alter the table and drop or disable its triggers");
                AddIf(violations, reader.GetBoolean(3), $"{role} can UPDATE the account or the tenant of a row in {table}");
                foreach (var privilege in reader.GetFieldValue<string[]>(4))
                {
                    violations.Add($"{role} holds {privilege} on {table}, which the ledger never grants it");
                }
            }
        }

        await using (var command = new NpgsqlCommand(RowSecuritySql, connection, transaction))
        {
            command.Parameters.AddWithValue("tables", LedgerRowSecurity.Tables.Select(t => t.Table).ToArray());
            command.Parameters.AddWithValue("policy", LedgerRowSecurity.Policy);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var table = reader.GetString(0);
                if (!reader.GetBoolean(1))
                {
                    continue;
                }

                AddIf(violations, !reader.GetBoolean(2), $"row level security is off on {table}, so {role} sees every tenant's rows");
                AddIf(violations, !reader.GetBoolean(3), $"row level security is not forced on {table}, so its owner sees every tenant's rows");
                AddIf(violations, reader.GetInt32(4) != 1, $"{table} must carry exactly one policy, {LedgerRowSecurity.Policy}, and has {reader.GetInt32(4)}");
                var tenantOfRow = LedgerRowSecurity.Tables.Single(t => t.Table == table).Tenant;
                AddIf(violations, !IsolatesByTenant(reader.IsDBNull(5) ? null : reader.GetString(5), tenantOfRow)
                    || !IsolatesByTenant(reader.IsDBNull(6) ? null : reader.GetString(6), tenantOfRow),
                    $"{table} has no {LedgerRowSecurity.Policy} policy that limits every command of every role to the tenant in lab.tenant");
            }
        }

        return violations;
    }

    /// <summary>
    /// Whether a policy expression, as Postgres prints it back, compares the row's tenant with lab.tenant. Postgres normalizes the text
    /// (casts, parentheses), so this reads the parts it keeps: the column or account expression, the setting and the NULLIF of an empty one.
    /// </summary>
    private static bool IsolatesByTenant(string? expression, string tenantOfRow) =>
        expression is not null
        && expression.Contains(tenantOfRow.Split('(')[0], StringComparison.Ordinal)
        && expression.Contains("current_setting('lab.tenant'", StringComparison.Ordinal)
        && expression.Contains("NULLIF(", StringComparison.Ordinal)
        && !expression.Contains(" OR ", StringComparison.OrdinalIgnoreCase);

    private static void AddIf(List<string> violations, bool condition, string violation)
    {
        if (condition)
        {
            violations.Add(violation);
        }
    }
}
