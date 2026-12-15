using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Accounts.Infrastructure;
using Lab.Projections;
using Lab.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Lab.Accounts.IntegrationTests.StatementSearchTests;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// Merchant autocomplete over a real Postgres, one database per test. The suggestions come from a table with one row per distinct
/// merchant of each account, kept by the same projection that indexes the statement lines.
/// </summary>
public sealed class MerchantAutocompleteTests
{
    private static Task<HttpResponseMessage> SuggestAsync(HttpClient client, Guid account, string token, string query) =>
        client.SendAsync(Request(HttpMethod.Get, $"/accounts/{account}/statement/merchants?{query}", token));

    private static async Task<MerchantSuggestionsResponse> SuggestOkAsync(HttpClient client, Guid account, string token, string prefix)
    {
        var response = await SuggestAsync(client, account, token, $"prefix={Uri.EscapeDataString(prefix)}");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<MerchantSuggestionsResponse>())!;
    }

    private static SearchLine Line(string tenant, Guid account, long revision, string merchant) =>
        new(tenant, account, revision, "card-purchase", "CardPurchaseAuthorized", -10m, DateTimeOffset.UtcNow, null, merchant, null, null,
            SearchConfigs.Portuguese, SearchText.Fold(merchant));

    [RequiresInfraFact(5432)]
    public async Task Prefix_matches_come_first_folded_distinct_and_by_use()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var (_, account, token) = await OpenAsync(client, "pt");

        foreach (var merchant in new[] { "Padaria Estrela", "Café Padre Cícero", "Pão de Açúcar", "Padaria Estrela", "Posto Ipiranga", "padaria  estrela" })
        {
            await CardAsync(client, account, token, merchant);
        }

        await CaughtUpAsync(client, account, token);

        var pa = await SuggestOkAsync(client, account, token, "PA");
        pa.Prefix.ShouldBe("PA");
        pa.Items.Select(i => i.Merchant).ShouldBe(["padaria  estrela", "Pão de Açúcar", "Café Padre Cícero"]);
        pa.Items.Select(i => i.Uses).ShouldBe([3L, 1L, 1L]);
        pa.Items.ShouldAllBe(i => i.Match == MerchantSuggestionMatches.Prefix);

        (await SuggestOkAsync(client, account, token, "pão d")).Items.Single().Merchant.ShouldBe("Pão de Açúcar");
        (await SuggestOkAsync(client, account, token, "cic")).Items.Single().Merchant.ShouldBe("Café Padre Cícero");
    }

    [RequiresInfraFact(5432)]
    public async Task A_typo_still_suggests_the_merchant_after_the_prefix_matches()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var (_, account, token) = await OpenAsync(client, "pt");
        await CardAsync(client, account, token, "Padaria Estrela");
        await CardAsync(client, account, token, "Mercado Central");
        await CardAsync(client, account, token, "Padre Ramos Livraria");
        await CardAsync(client, account, token, "500 Bar");
        await CaughtUpAsync(client, account, token);

        var typo = await SuggestOkAsync(client, account, token, "padria");
        typo.Items.Select(i => (i.Merchant, i.Match)).ShouldContain(("Padaria Estrela", MerchantSuggestionMatches.Fuzzy));

        var mixed = await SuggestOkAsync(client, account, token, "padr");
        mixed.Items[0].ShouldSatisfyAllConditions(
            i => i.Merchant.ShouldBe("Padre Ramos Livraria"),
            i => i.Match.ShouldBe(MerchantSuggestionMatches.Prefix));

        (await SuggestOkAsync(client, account, token, "mercdo")).Items.Select(i => i.Merchant).ShouldContain("Mercado Central");
        (await SuggestOkAsync(client, account, token, "xyzzy")).Items.ShouldBeEmpty();
        (await SuggestOkAsync(client, account, token, "500")).Items[0].Match.ShouldBe(MerchantSuggestionMatches.Prefix);
        (await SuggestOkAsync(client, account, token, "50%")).Items.ShouldNotContain(i => i.Match == MerchantSuggestionMatches.Prefix);
    }

    [RequiresInfraFact(5432)]
    public async Task Another_tenant_and_another_customer_get_404_and_never_see_a_merchant()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var (_, account, token) = await OpenAsync(client, "pt");
        var (_, neighbour, neighbourToken) = await OpenAsync(client, "pt");
        await CardAsync(client, account, token, "Padaria Estrela");
        await CardAsync(client, neighbour, neighbourToken, "Padaria Segredo");
        await CaughtUpAsync(client, account, token);
        await CaughtUpAsync(client, neighbour, neighbourToken);

        var stranger = Guid.NewGuid();
        foreach (var other in new[] { Token(stranger, "en"), neighbourToken, Token(stranger, "pt") })
        {
            var response = await SuggestAsync(client, account, other, "prefix=pad");
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await TitleAsync(response)).ShouldBe("aggregate.not_found");
        }

        (await SuggestOkAsync(client, account, token, "pad")).Items.Select(i => i.Merchant).ShouldBe(["Padaria Estrela"]);

        var store = host.Services.GetRequiredService<IStatementSearchStore>();
        var crossTenant = await store.SuggestMerchantsAsync(
            new MerchantSuggestionQuery("en", account, "pad", true, 10, TimeSpan.FromSeconds(1)), default);
        crossTenant.Items.ShouldBeEmpty();
        crossTenant.TimedOut.ShouldBeFalse();
    }

    [RequiresInfraFact(5432)]
    public async Task The_inputs_are_bounded()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var (_, account, token) = await OpenAsync(client, "pt");

        foreach (var (query, title) in new[]
        {
            ("prefix=", "search.invalid_prefix"), ("prefix=%20", "search.invalid_prefix"), ($"prefix={new string('a', 51)}", "search.invalid_prefix"),
            ("limit=5", "search.invalid_prefix"), ("prefix=pad&limit=0", "search.invalid_limit"), ("prefix=pad&limit=11", "search.invalid_limit"),
        })
        {
            var response = await SuggestAsync(client, account, token, query);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, query);
            (await TitleAsync(response)).ShouldBe(title, query);
        }
    }

    [RequiresInfraFact(5432)]
    public async Task Applying_a_line_twice_or_rebuilding_by_replay_keeps_the_same_counts()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var (_, account, token) = await OpenAsync(client, "pt");
        await CardAsync(client, account, token, "Padaria Estrela");
        await CardAsync(client, account, token, "Padaria Estrela");
        await CaughtUpAsync(client, account, token);
        var before = await SuggestOkAsync(client, account, token, "pad");
        before.Items.Single().Uses.ShouldBe(2);

        var store = host.Services.GetRequiredService<IStatementSearchStore>();
        var indexed = (await FindAsync(client, account, token, "padaria")).Items[0].Revision;
        var again = Line("pt", account, indexed, "Padaria Estrela");
        await store.ApplyAsync("another-projection", 1, null, again, default);
        await store.ApplyAsync("another-projection", 1, null, again, default);
        (await SuggestOkAsync(client, account, token, "pad")).Items.Single().Uses.ShouldBe(2);

        await host.Services.GetRequiredService<IProjectionRebuilder>().RebuildAsync(StatementSearchProjection.ProjectionName, default);
        await CaughtUpAsync(client, account, token);

        var after = await SuggestOkAsync(client, account, token, "pad");
        after.Items.Select(i => (i.Merchant, i.Uses, i.Match)).ShouldBe(before.Items.Select(i => (i.Merchant, i.Uses, i.Match)));
    }

    /// <summary>
    /// A database indexed before the suggestions table existed has lines and a checkpoint past them. Dropping the table stands in for that
    /// older schema: creating it again fills it from the lines, with the same rows the projection had written one event at a time.
    /// </summary>
    [RequiresInfraFact(5432)]
    public async Task A_database_indexed_before_the_table_existed_gets_its_merchants_backfilled()
    {
        var database = await NewDatabaseAsync();
        await using (var host = NewHost(database))
        {
            using var client = host.CreateClient();
            var (_, account, token) = await OpenAsync(client, "pt");
            var (_, neighbour, neighbourToken) = await OpenAsync(client, "pt");
            foreach (var merchant in new[] { "Padaria Estrela", "Café Padre Cícero", " padaria  ESTRELA ", "Posto Ipiranga" })
            {
                await CardAsync(client, account, token, merchant);
            }

            await CardAsync(client, neighbour, neighbourToken, "Padaria Estrela");
            await CaughtUpAsync(client, account, token);
            await CaughtUpAsync(client, neighbour, neighbourToken);
        }

        await using var dataSource = NpgsqlDataSource.Create(database);
        var projected = await MerchantRowsAsync(dataSource);
        projected.Count.ShouldBe(4);
        projected.ShouldContain(r => r.Contains("padaria estrela|padaria  ESTRELA|2|", StringComparison.Ordinal));

        await using (var drop = dataSource.CreateCommand("DROP TABLE statement_search_merchants"))
        {
            await drop.ExecuteNonQueryAsync();
        }

        await PostgresStatementSearchStore.EnsureAsync(dataSource, default);
        (await MerchantRowsAsync(dataSource)).ShouldBe(projected);

        await PostgresStatementSearchStore.EnsureAsync(dataSource, default);
        (await MerchantRowsAsync(dataSource)).ShouldBe(projected);
    }

    private static async Task<List<string>> MerchantRowsAsync(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT tenant_id, account_id, merchant_key, merchant, uses, last_at FROM statement_search_merchants ORDER BY account_id, merchant_key");
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add($"{reader.GetString(0)}|{reader.GetGuid(1)}|{reader.GetString(2)}|{reader.GetString(3)}|{reader.GetInt64(4)}|{reader.GetDateTime(5):O}");
        }

        return rows;
    }

    /// <summary>
    /// An exclusive lock on the suggestions table makes the query wait, which is the stand-in for a slow database. The statement timeout
    /// cancels it at the budget, the store reports a time out, and the endpoint answers 503 instead of an empty list.
    /// </summary>
    [RequiresInfraFact(5432)]
    public async Task A_query_that_outlives_its_budget_is_cancelled_and_answers_503()
    {
        var database = await NewDatabaseAsync();
        await using var host = NewHost(database).WithWebHostBuilder(b => b.UseSetting("Search:SuggestTimeoutMilliseconds", "150"));
        using var client = host.CreateClient();
        var (_, account, token) = await OpenAsync(client, "pt");
        await CardAsync(client, account, token, "Padaria Estrela");
        await CaughtUpAsync(client, account, token);
        (await SuggestOkAsync(client, account, token, "pad")).Items.Count.ShouldBe(1);

        await using var blocker = NpgsqlDataSource.Create(database);
        await using var connection = await blocker.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using (var lockTable = new NpgsqlCommand("LOCK TABLE statement_search_merchants IN ACCESS EXCLUSIVE MODE", connection, tx))
        {
            await lockTable.ExecuteNonQueryAsync();
        }

        var store = host.Services.GetRequiredService<IStatementSearchStore>();
        var clock = Stopwatch.StartNew();
        var direct = await store.SuggestMerchantsAsync(new MerchantSuggestionQuery("pt", account, "pad", true, 8, TimeSpan.FromMilliseconds(150)), default);
        clock.Stop();
        direct.TimedOut.ShouldBeTrue();
        direct.Items.ShouldBeEmpty();
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));

        var response = await SuggestAsync(client, account, token, "prefix=pad");
        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await TitleAsync(response)).ShouldBe("search.suggest_timeout");

        await tx.RollbackAsync();
        (await SuggestOkAsync(client, account, token, "pad")).Items.Count.ShouldBe(1);
    }

    /// <summary>
    /// Fifty thousand merchants across many tenants and accounts, one account holding five thousand of them. With statistics in place the
    /// planner narrows both the prefix and the fuzzy query to that one account through the primary key and only then filters, so the cost
    /// follows the merchants of the account, never the whole table.
    /// </summary>
    [RequiresInfraFact(5432)]
    public async Task The_suggestion_queries_use_an_index_not_a_sequential_scan()
    {
        await using var dataSource = NpgsqlDataSource.Create(await NewDatabaseAsync());
        await PostgresStatementSearchStore.EnsureAsync(dataSource, default);
        var big = Guid.NewGuid();
        await using (var seed = dataSource.CreateCommand("""
            INSERT INTO statement_search_merchants (tenant_id, account_id, merchant_key, merchant, uses, last_at)
            SELECT 't' || (g % 50), ('00000000-0000-4000-8000-' || lpad((g % 500)::text, 12, '0'))::uuid, 'loja ' || g, 'Loja ' || g, 1, now()
            FROM generate_series(1, 45000) g;
            INSERT INTO statement_search_merchants (tenant_id, account_id, merchant_key, merchant, uses, last_at)
            SELECT 'pt', @big, CASE WHEN g % 500 = 0 THEN 'padaria estrela ' || g ELSE 'loja ' || g END, 'Loja ' || g, g % 7 + 1, now()
            FROM generate_series(1, 5000) g;
            ANALYZE statement_search_merchants;
            """))
        {
            seed.Parameters.AddWithValue("big", big);
            await seed.ExecuteNonQueryAsync();
        }

        foreach (var sql in new[] { PostgresStatementSearchStore.SuggestPrefixSql, PostgresStatementSearchStore.SuggestFuzzySql })
        {
            var plan = new StringBuilder();
            await using var connection = await dataSource.OpenConnectionAsync();
            await using (var threshold = new NpgsqlCommand("SET pg_trgm.word_similarity_threshold = 0.4", connection))
            {
                await threshold.ExecuteNonQueryAsync();
            }

            await using var explain = new NpgsqlCommand("EXPLAIN " + sql, connection);
            explain.Parameters.AddWithValue("tenant", "pt");
            explain.Parameters.AddWithValue("account", big);
            explain.Parameters.AddWithValue("prefix", "padaria");
            explain.Parameters.AddWithValue("starts", "padaria%");
            explain.Parameters.AddWithValue("word", "% padaria%");
            explain.Parameters.AddWithValue("take", 8);
            await using var reader = await explain.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                plan.AppendLine(reader.GetString(0));
            }

            var text = plan.ToString();
            text.ShouldNotContain("Seq Scan", customMessage: text);
            text.ShouldContain("statement_search_merchants_pkey", customMessage: text);
            text.ShouldContain("Index Cond: ((tenant_id = 'pt'::text) AND (account_id = ", customMessage: text);
        }

        var found = await new PostgresStatementSearchStore(dataSource).SuggestMerchantsAsync(
            new MerchantSuggestionQuery("pt", big, "padaria", true, 10, TimeSpan.FromSeconds(1)), default);
        found.TimedOut.ShouldBeFalse();
        found.Items.Count.ShouldBe(10);
        found.Items.ShouldAllBe(i => i.Match == MerchantSuggestionMatches.Prefix);
    }

    [Theory]
    [InlineData("padaria", "padaria")]
    [InlineData("50%", "50\\%")]
    [InlineData("a_b", "a\\_b")]
    [InlineData("c:\\x", "c:\\\\x")]
    public void Like_wildcards_typed_by_the_user_match_only_themselves(string typed, string escaped) =>
        PostgresStatementSearchStore.EscapeLike(typed).ShouldBe(escaped);

    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData(" Padaria  ESTRELA ", "padaria estrela")]
    public void The_merchant_key_folds_like_the_prefix(string? merchant, string? key) =>
        PostgresStatementSearchStore.MerchantKey(merchant).ShouldBe(key);
}
