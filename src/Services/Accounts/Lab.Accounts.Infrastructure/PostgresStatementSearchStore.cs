using Lab.Accounts.Application;
using Lab.Postgres;
using Npgsql;
using NpgsqlTypes;

namespace Lab.Accounts.Infrastructure;

/// <summary>
/// Statement search on Postgres full text. The tsvector is a generated column, so what is indexed always follows from the row: the
/// merchant with weight A and the reference with weight B, parsed by the configuration the account was opened with. One GIN index over
/// (tenant_id, account_id, document) answers the tenant filter, the account filter and the text match in a single bitmap scan.
/// </summary>
public sealed class PostgresStatementSearchStore(NpgsqlDataSource dataSource) : IStatementSearchStore
{
    private const long SchemaLock = 0x5EA2C4;

    public const string Schema = """
        CREATE EXTENSION IF NOT EXISTS unaccent;
        CREATE EXTENSION IF NOT EXISTS pg_trgm;
        CREATE EXTENSION IF NOT EXISTS btree_gin;
        DO $$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_ts_config WHERE cfgname = 'lab_portuguese') THEN
                CREATE TEXT SEARCH CONFIGURATION lab_portuguese (COPY = pg_catalog.portuguese);
                ALTER TEXT SEARCH CONFIGURATION lab_portuguese
                    ALTER MAPPING FOR asciiword, asciihword, hword_asciipart, word, hword, hword_part WITH unaccent, portuguese_stem;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_ts_config WHERE cfgname = 'lab_english') THEN
                CREATE TEXT SEARCH CONFIGURATION lab_english (COPY = pg_catalog.english);
                ALTER TEXT SEARCH CONFIGURATION lab_english
                    ALTER MAPPING FOR asciiword, asciihword, hword_asciipart, word, hword, hword_part WITH unaccent, english_stem;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_ts_config WHERE cfgname = 'lab_simple') THEN
                CREATE TEXT SEARCH CONFIGURATION lab_simple (COPY = pg_catalog.simple);
                ALTER TEXT SEARCH CONFIGURATION lab_simple
                    ALTER MAPPING FOR asciiword, asciihword, hword_asciipart, word, hword, hword_part WITH unaccent, simple;
            END IF;
        END $$;
        CREATE TABLE IF NOT EXISTS statement_search_accounts (
            account_id uuid PRIMARY KEY,
            tenant_id text NOT NULL,
            holder_id uuid NOT NULL,
            config regconfig NOT NULL);
        CREATE TABLE IF NOT EXISTS statement_search_lines (
            tenant_id text NOT NULL,
            account_id uuid NOT NULL,
            revision bigint NOT NULL,
            kind text NOT NULL,
            event_type text NOT NULL,
            amount numeric NOT NULL,
            at timestamptz NOT NULL,
            reference text NULL,
            merchant text NULL,
            counterparty_account_id uuid NULL,
            correlation_id text NULL,
            config regconfig NOT NULL,
            fuzzy text NOT NULL,
            document tsvector GENERATED ALWAYS AS (
                setweight(to_tsvector(config, coalesce(merchant, '')), 'A') ||
                setweight(to_tsvector(config, coalesce(reference, '')), 'B')) STORED,
            PRIMARY KEY (tenant_id, account_id, revision));
        CREATE INDEX IF NOT EXISTS ix_statement_search_document ON statement_search_lines USING gin (tenant_id, account_id, document);
        CREATE INDEX IF NOT EXISTS ix_statement_search_fuzzy ON statement_search_lines USING gin (tenant_id, account_id, fuzzy gin_trgm_ops);
        CREATE TABLE IF NOT EXISTS statement_search_merchants (
            tenant_id text NOT NULL,
            account_id uuid NOT NULL,
            merchant_key text COLLATE "C" NOT NULL,
            merchant text NOT NULL,
            uses bigint NOT NULL,
            last_at timestamptz NOT NULL,
            PRIMARY KEY (tenant_id, account_id, merchant_key));
        CREATE TABLE IF NOT EXISTS statement_search_checkpoints (
            projection text PRIMARY KEY,
            position bigint NOT NULL);
        ALTER TABLE statement_search_checkpoints ADD COLUMN IF NOT EXISTS fence bigint NOT NULL DEFAULT 0;
        """;

    private const string Columns =
        "l.tenant_id, l.account_id, l.revision, l.kind, l.event_type, l.amount, l.at, l.reference, l.merchant, l.counterparty_account_id, l.correlation_id, l.config::text, l.fuzzy";

    public const string FullTextSql = $"""
        SELECT {Columns}, ts_rank_cd(l.document, websearch_to_tsquery(@config::regconfig, @text)) AS rank
        FROM statement_search_lines l
        WHERE l.tenant_id = @tenant AND l.account_id = @account AND l.document @@ websearch_to_tsquery(@config::regconfig, @text)
        ORDER BY rank DESC, l.at DESC, l.revision DESC
        LIMIT @take OFFSET @offset
        """;

    public const string FuzzySql = $"""
        SELECT {Columns}, word_similarity(@text, l.fuzzy) AS rank
        FROM statement_search_lines l
        WHERE l.tenant_id = @tenant AND l.account_id = @account AND @text <% l.fuzzy
        ORDER BY rank DESC, l.at DESC, l.revision DESC
        LIMIT @take OFFSET @offset
        """;

    private const string SuggestPrefix = "m.merchant_key LIKE @starts ESCAPE '\\' OR m.merchant_key LIKE @word ESCAPE '\\'";

    public static readonly string SuggestPrefixSql = Suggest(SuggestPrefix);

    public static readonly string SuggestFuzzySql = Suggest($"{SuggestPrefix} OR @prefix <% m.merchant_key");

    /// <summary>Prefix matches first, then merchants whose trigrams are close enough to absorb a typo, best first within each group.</summary>
    private static string Suggest(string filter) => $"""
        SELECT s.merchant, s.uses, s.last_at, s.prefix, s.score
        FROM (
            SELECT m.merchant, m.merchant_key, m.uses, m.last_at, ({SuggestPrefix}) AS prefix,
                   (m.merchant_key LIKE @starts ESCAPE '\') AS starts, word_similarity(@prefix, m.merchant_key) AS score
            FROM statement_search_merchants m
            WHERE m.tenant_id = @tenant AND m.account_id = @account AND ({filter})) s
        ORDER BY s.prefix DESC, s.starts DESC, CASE WHEN s.prefix THEN 0 ELSE s.score END DESC, s.uses DESC, s.last_at DESC, s.merchant_key
        LIMIT @take
        """;

    private const string QueryCanceled = "57014";

    /// <summary>Below the pg_trgm default of 0.6, so one missing or swapped letter in a short merchant name still finds it.</summary>
    public const double FuzzyThreshold = 0.4;

    private Task? _schema;

    public bool Searchable => true;

    /// <summary>The schema is created on first use and again after a failed attempt, so a Postgres that starts late does not need a restart.</summary>
    private Task ReadyAsync()
    {
        var schema = _schema;
        if (schema is null || schema.IsFaulted || schema.IsCanceled)
        {
            _schema = schema = EnsureAsync(dataSource, CancellationToken.None);
        }

        return schema;
    }

    public static async Task EnsureAsync(NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, tx))
        {
            gate.Parameters.AddWithValue("key", SchemaLock);
            await gate.ExecuteNonQueryAsync(ct);
        }

        bool backfill;
        await using (var probe = new NpgsqlCommand(
            "SELECT to_regclass('statement_search_merchants') IS NULL AND to_regclass('statement_search_lines') IS NOT NULL", connection, tx))
        {
            backfill = (bool)(await probe.ExecuteScalarAsync(ct))!;
        }

        await using (var ddl = new NpgsqlCommand(Schema, connection, tx))
        {
            await ddl.ExecuteNonQueryAsync(ct);
        }

        if (backfill)
        {
            await BackfillMerchantsAsync(connection, tx, ct);
        }

        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// A database indexed before the suggestions table existed already has lines and a checkpoint past them, so the projection would
    /// never count those merchants. The table is filled once, when it is created, by walking the lines of each account in revision order
    /// and applying the same rule as <see cref="ApplyAsync"/>, which gives the rows a replay from event zero would give.
    /// </summary>
    private static async Task BackfillMerchantsAsync(NpgsqlConnection connection, NpgsqlTransaction tx, CancellationToken ct)
    {
        var rows = new Dictionary<(string Tenant, Guid Account, string Key), (string Merchant, long Uses, DateTime LastAt)>();
        await using (var read = new NpgsqlCommand(
            "SELECT tenant_id, account_id, merchant, at FROM statement_search_lines WHERE merchant IS NOT NULL ORDER BY tenant_id, account_id, revision",
            connection, tx))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var merchant = reader.GetString(2);
                if (MerchantKey(merchant) is not { } key)
                {
                    continue;
                }

                var at = reader.GetDateTime(3);
                var id = (reader.GetString(0), reader.GetGuid(1), key);
                rows[id] = rows.TryGetValue(id, out var row)
                    ? (at >= row.LastAt ? merchant.Trim() : row.Merchant, row.Uses + 1, at > row.LastAt ? at : row.LastAt)
                    : (merchant.Trim(), 1, at);
            }
        }

        foreach (var ((tenant, account, key), (merchant, uses, lastAt)) in rows)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO statement_search_merchants (tenant_id, account_id, merchant_key, merchant, uses, last_at)
                VALUES (@tenant, @account, @key, @merchant, @uses, @at)
                """, connection, tx);
            insert.Parameters.AddWithValue("tenant", tenant);
            insert.Parameters.AddWithValue("account", account);
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.AddWithValue("merchant", merchant);
            insert.Parameters.AddWithValue("uses", uses);
            insert.Parameters.AddWithValue("at", lastAt);
            await insert.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<SearchAccount?> AccountAsync(Guid accountId, CancellationToken ct)
    {
        await ReadyAsync();
        await using var command = dataSource.CreateCommand(
            "SELECT account_id, tenant_id, holder_id, config::text FROM statement_search_accounts WHERE account_id = @account");
        command.Parameters.AddWithValue("account", accountId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new SearchAccount(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetString(3))
            : null;
    }

    public async Task ApplyAsync(string projection, long position, SearchAccount? opened, SearchLine? line, CancellationToken ct)
    {
        await ReadyAsync();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PostgresCheckpointFence.ClaimAsync(connection, tx, "statement_search_checkpoints", projection, ct);

        if (opened is not null)
        {
            await using var account = new NpgsqlCommand("""
                INSERT INTO statement_search_accounts (account_id, tenant_id, holder_id, config)
                VALUES (@account, @tenant, @holder, @config::regconfig)
                ON CONFLICT (account_id) DO NOTHING
                """, connection, tx);
            account.Parameters.AddWithValue("account", opened.AccountId);
            account.Parameters.AddWithValue("tenant", opened.TenantId);
            account.Parameters.AddWithValue("holder", opened.HolderId);
            account.Parameters.AddWithValue("config", opened.Config);
            await account.ExecuteNonQueryAsync(ct);
        }

        if (line is not null)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO statement_search_lines
                    (tenant_id, account_id, revision, kind, event_type, amount, at, reference, merchant, counterparty_account_id, correlation_id, config, fuzzy)
                VALUES (@tenant, @account, @revision, @kind, @eventType, @amount, @at, @reference, @merchant, @counterparty, @correlation, @config::regconfig, @fuzzy)
                ON CONFLICT (tenant_id, account_id, revision) DO NOTHING
                """, connection, tx);
            insert.Parameters.AddWithValue("tenant", line.TenantId);
            insert.Parameters.AddWithValue("account", line.AccountId);
            insert.Parameters.AddWithValue("revision", line.Revision);
            insert.Parameters.AddWithValue("kind", line.Kind);
            insert.Parameters.AddWithValue("eventType", line.EventType);
            insert.Parameters.AddWithValue("amount", line.Amount);
            insert.Parameters.AddWithValue("at", line.At.ToUniversalTime());
            insert.Parameters.Add(new NpgsqlParameter("reference", NpgsqlDbType.Text) { Value = (object?)line.Reference ?? DBNull.Value });
            insert.Parameters.Add(new NpgsqlParameter("merchant", NpgsqlDbType.Text) { Value = (object?)line.Merchant ?? DBNull.Value });
            insert.Parameters.Add(new NpgsqlParameter("counterparty", NpgsqlDbType.Uuid) { Value = (object?)line.CounterpartyAccountId ?? DBNull.Value });
            insert.Parameters.Add(new NpgsqlParameter("correlation", NpgsqlDbType.Text) { Value = (object?)line.CorrelationId ?? DBNull.Value });
            insert.Parameters.AddWithValue("config", line.Config);
            insert.Parameters.AddWithValue("fuzzy", line.Fuzzy);
            var added = await insert.ExecuteNonQueryAsync(ct);
            if (added == 1 && MerchantKey(line.Merchant) is { } key)
            {
                await using var merchant = new NpgsqlCommand("""
                    INSERT INTO statement_search_merchants AS m (tenant_id, account_id, merchant_key, merchant, uses, last_at)
                    VALUES (@tenant, @account, @key, @merchant, 1, @at)
                    ON CONFLICT (tenant_id, account_id, merchant_key) DO UPDATE SET
                        uses = m.uses + 1,
                        merchant = CASE WHEN EXCLUDED.last_at >= m.last_at THEN EXCLUDED.merchant ELSE m.merchant END,
                        last_at = GREATEST(m.last_at, EXCLUDED.last_at)
                    """, connection, tx);
                merchant.Parameters.AddWithValue("tenant", line.TenantId);
                merchant.Parameters.AddWithValue("account", line.AccountId);
                merchant.Parameters.AddWithValue("key", key);
                merchant.Parameters.AddWithValue("merchant", line.Merchant!.Trim());
                merchant.Parameters.AddWithValue("at", line.At.ToUniversalTime());
                await merchant.ExecuteNonQueryAsync(ct);
            }
        }

        await using (var checkpoint = new NpgsqlCommand("""
            INSERT INTO statement_search_checkpoints (projection, position) VALUES (@projection, @position)
            ON CONFLICT (projection) DO UPDATE SET position = GREATEST(statement_search_checkpoints.position, EXCLUDED.position)
            """, connection, tx))
        {
            checkpoint.Parameters.AddWithValue("projection", projection);
            checkpoint.Parameters.AddWithValue("position", position);
            await checkpoint.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<StatementSearchHit>> SearchAsync(StatementSearchQuery query, CancellationToken ct)
    {
        await ReadyAsync();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        if (query.Mode == SearchMode.Fuzzy)
        {
            await using var threshold = new NpgsqlCommand("SELECT set_config('pg_trgm.word_similarity_threshold', @threshold, true)", connection, tx);
            threshold.Parameters.AddWithValue("threshold", FuzzyThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await threshold.ExecuteNonQueryAsync(ct);
        }

        await using var command = new NpgsqlCommand(query.Mode == SearchMode.FullText ? FullTextSql : FuzzySql, connection, tx);
        Bind(command, query);
        command.Parameters.AddWithValue("take", query.Take);
        command.Parameters.AddWithValue("offset", query.Offset);

        var hits = new List<StatementSearchHit>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var line = new SearchLine(
                reader.GetString(0), reader.GetGuid(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4), reader.GetDecimal(5),
                new DateTimeOffset(reader.GetDateTime(6), TimeSpan.Zero),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetGuid(9), reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetString(11), reader.GetString(12));
            hits.Add(new StatementSearchHit(line, Convert.ToDouble(reader.GetValue(13), System.Globalization.CultureInfo.InvariantCulture)));
        }

        await reader.DisposeAsync();
        await tx.CommitAsync(ct);
        return hits;
    }

    public async Task<bool> AnyFullTextMatchAsync(StatementSearchQuery query, CancellationToken ct)
    {
        await ReadyAsync();
        await using var command = dataSource.CreateCommand("""
            SELECT EXISTS (
                SELECT 1 FROM statement_search_lines l
                WHERE l.tenant_id = @tenant AND l.account_id = @account AND l.document @@ websearch_to_tsquery(@config::regconfig, @text))
            """);
        Bind(command, query);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task<MerchantSuggestions> SuggestMerchantsAsync(MerchantSuggestionQuery query, CancellationToken ct)
    {
        await ReadyAsync();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var settings = new NpgsqlCommand(
            "SELECT set_config('statement_timeout', @timeout, true), set_config('pg_trgm.word_similarity_threshold', @threshold, true)",
            connection, tx))
        {
            settings.Parameters.AddWithValue("timeout", $"{Math.Max(1, (long)query.Budget.TotalMilliseconds)}ms");
            settings.Parameters.AddWithValue("threshold", FuzzyThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await settings.ExecuteNonQueryAsync(ct);
        }

        var escaped = EscapeLike(query.Prefix);
        await using var command = new NpgsqlCommand(query.Fuzzy ? SuggestFuzzySql : SuggestPrefixSql, connection, tx);
        command.Parameters.AddWithValue("tenant", query.TenantId);
        command.Parameters.AddWithValue("account", query.AccountId);
        command.Parameters.AddWithValue("prefix", query.Prefix);
        command.Parameters.AddWithValue("starts", escaped + "%");
        command.Parameters.AddWithValue("word", "% " + escaped + "%");
        command.Parameters.AddWithValue("take", query.Take);

        var items = new List<MerchantSuggestion>();
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                items.Add(new MerchantSuggestion(
                    reader.GetString(0),
                    reader.GetBoolean(3) ? MerchantSuggestionMatches.Prefix : MerchantSuggestionMatches.Fuzzy,
                    Convert.ToDouble(reader.GetValue(4), System.Globalization.CultureInfo.InvariantCulture),
                    reader.GetInt64(1),
                    new DateTimeOffset(reader.GetDateTime(2), TimeSpan.Zero)));
            }
        }
        catch (PostgresException e) when (e.SqlState == QueryCanceled && !ct.IsCancellationRequested)
        {
            return new MerchantSuggestions([], TimedOut: true);
        }

        await tx.CommitAsync(ct);
        return new MerchantSuggestions(items, TimedOut: false);
    }

    /// <summary>The key a merchant is grouped and matched by: folded like the fuzzy column, or null when the line has no merchant.</summary>
    public static string? MerchantKey(string? merchant) =>
        SearchText.Fold(merchant ?? string.Empty) is { Length: > 0 } key ? key : null;

    public static string EscapeLike(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    public async Task<long?> GetCheckpointAsync(string projection, CancellationToken ct)
    {
        await ReadyAsync();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PostgresCheckpointFence.ClaimAsync(connection, tx, "statement_search_checkpoints", projection, ct);
        await using var command = new NpgsqlCommand(
            "SELECT position FROM statement_search_checkpoints WHERE projection = @projection AND position >= 0", connection, tx);
        command.Parameters.AddWithValue("projection", projection);
        var position = await command.ExecuteScalarAsync(ct) is long p ? p : (long?)null;
        await tx.CommitAsync(ct);
        return position;
    }

    public async Task ResetAsync(string projection, CancellationToken ct)
    {
        await ReadyAsync();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PostgresCheckpointFence.ClaimAsync(connection, tx, "statement_search_checkpoints", projection, ct);
        await using (var command = new NpgsqlCommand(
            "TRUNCATE statement_search_lines, statement_search_accounts, statement_search_merchants; UPDATE statement_search_checkpoints SET position = -1 WHERE projection = @projection",
            connection, tx))
        {
            command.Parameters.AddWithValue("projection", projection);
            await command.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    private static void Bind(NpgsqlCommand command, StatementSearchQuery query)
    {
        command.Parameters.AddWithValue("tenant", query.TenantId);
        command.Parameters.AddWithValue("account", query.AccountId);
        command.Parameters.AddWithValue("text", query.Text);
        if (query.Mode == SearchMode.FullText)
        {
            command.Parameters.AddWithValue("config", query.Config);
        }
    }
}
