using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Accounts.Infrastructure;
using Lab.Auth;
using Lab.Projections;
using Lab.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// Statement search over a real Postgres. Each test gets its own database, so the text search configurations, the GIN indexes and the
/// planner statistics are exactly what the service creates. Tenant pt writes in pt-BR and tenant en in en-GB.
/// </summary>
public sealed class StatementSearchTests
{
    private const string Admin = "Host=localhost;Username=lab;Password=lab;Database=ledger";

    private static readonly AuthSettings Settings = new(new string('s', 48));

    internal static async Task<string> NewDatabaseAsync()
    {
        var name = "lab_search_" + Guid.NewGuid().ToString("N")[..10];
        await using var admin = NpgsqlDataSource.Create(Admin);
        await using var create = admin.CreateCommand($"CREATE DATABASE {name}");
        await create.ExecuteNonQueryAsync();
        return $"Host=localhost;Username=lab;Password=lab;Database={name}";
    }

    internal static WebApplicationFactory<Program> NewHost(string connection) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Auth:SigningKey", Settings.SigningKey)
            .UseSetting("Kafka:BootstrapServers", string.Empty)
            .UseSetting("Search:ConnectionString", connection)
            .UseSetting("Tenants:pt:Settings:Locale", "pt-BR")
            .UseSetting("Tenants:en:Settings:Locale", "en-GB"));

    internal static string Token(Guid holder, string tenant, string role = LabRoles.Customer) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(holder.ToString(), role, TimeSpan.FromMinutes(10), tenant).Value;

    internal static HttpRequestMessage Request(HttpMethod method, string url, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (method == HttpMethod.Post)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        }

        return request;
    }

    internal static async Task PostAsync(HttpClient client, string url, string token, object body)
    {
        var response = await client.SendAsync(Request(HttpMethod.Post, url, token, body));
        response.IsSuccessStatusCode.ShouldBeTrue($"{url} answered {(int)response.StatusCode}");
    }

    internal static async Task<(Guid Holder, Guid Account, string Token)> OpenAsync(HttpClient client, string tenant)
    {
        var holder = Guid.NewGuid();
        var token = Token(holder, tenant);
        var response = await client.SendAsync(Request(HttpMethod.Post, "/accounts", token, new OpenAccountRequest(holder, "BRL")));
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var account = (await response.Content.ReadFromJsonAsync<AccountResponse>())!;
        await PostAsync(client, $"/accounts/{account.AccountId}/deposits", token, new MoneyRequest(100_000m, "saldo inicial"));
        return (holder, account.AccountId, token);
    }

    internal static Task CardAsync(HttpClient client, Guid account, string token, string merchant, string? reference = null) =>
        PostAsync(client, $"/accounts/{account}/card-purchases", token, new CardPurchaseRequest(10m, merchant, reference));

    internal static Task DepositAsync(HttpClient client, Guid account, string token, string reference) =>
        PostAsync(client, $"/accounts/{account}/deposits", token, new MoneyRequest(10m, reference));

    internal static Task<HttpResponseMessage> SearchAsync(HttpClient client, Guid account, string token, string query) =>
        client.SendAsync(Request(HttpMethod.Get, $"/accounts/{account}/statement/search?{query}", token));

    internal static async Task<StatementSearchResponse> FindAsync(HttpClient client, Guid account, string token, string q, string extra = "")
    {
        var response = await SearchAsync(client, account, token, $"q={Uri.EscapeDataString(q)}{extra}");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<StatementSearchResponse>())!;
    }

    internal static async Task CaughtUpAsync(HttpClient client, Guid account, string token)
    {
        var sentinel = "zz" + string.Concat(Guid.NewGuid().ToString("N").Select(c => (char)('a' + (c % 26))));
        await DepositAsync(client, account, token, sentinel);
        await Eventually.AsyncValue(async () => (await FindAsync(client, account, token, sentinel)).Items.Count == 1 ? "ok" : null);
    }

    internal static async Task<string> TitleAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString()!;

    [RequiresInfraFact(5432)]
    public async Task The_merchant_outranks_the_same_word_in_the_description()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var (_, account, token) = await OpenAsync(client, "pt");

        await DepositAsync(client, account, token, "reembolso da padaria");
        await CardAsync(client, account, token, "Padaria Estrela", "lanche");
        await CardAsync(client, account, token, "Posto Ipiranga", "combustível");
        await CaughtUpAsync(client, account, token);

        var result = await FindAsync(client, account, token, "padaria");

        result.Match.ShouldBe(StatementSearchMatches.FullText);
        result.Items.Select(i => i.Kind).ShouldBe(["card-purchase", "deposit"]);
        result.Items[0].Merchant.ShouldBe("Padaria Estrela");
        result.Items[0].Rank.ShouldBeGreaterThan(result.Items[1].Rank);
    }

    [RequiresInfraFact(5432)]
    public async Task Portuguese_folds_accents_and_stems_plurals()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var (_, account, token) = await OpenAsync(client, "pt");

        await CardAsync(client, account, token, "Café São João", "pagamentos de farmácia");
        await DepositAsync(client, account, token, "Transferências recebidas");
        await CaughtUpAsync(client, account, token);

        (await FindAsync(client, account, token, "cafe sao joao")).Items.Single().Merchant.ShouldBe("Café São João");
        (await FindAsync(client, account, token, "farmacias")).Items.Single().Merchant.ShouldBe("Café São João");
        (await FindAsync(client, account, token, "pagamento")).Items.Single().Merchant.ShouldBe("Café São João");
        (await FindAsync(client, account, token, "transferencia")).Items.Single().Reference.ShouldBe("Transferências recebidas");
    }

    [RequiresInfraFact(5432)]
    public async Task English_folds_accents_and_stems_with_the_tenant_language()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var (_, account, token) = await OpenAsync(client, "en");

        await CardAsync(client, account, token, "Café Nero", "running shoes");
        await CardAsync(client, account, token, "Corner Groceries", "weekly subscriptions");
        await CaughtUpAsync(client, account, token);

        (await FindAsync(client, account, token, "cafe")).Items.Single().Merchant.ShouldBe("Café Nero");
        (await FindAsync(client, account, token, "run shoe")).Items.Single().Merchant.ShouldBe("Café Nero");
        (await FindAsync(client, account, token, "grocery subscription")).Items.Single().Merchant.ShouldBe("Corner Groceries");
    }

    [RequiresInfraFact(5432)]
    public async Task A_typo_falls_back_to_trigrams_only_when_no_word_matches()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var (_, account, token) = await OpenAsync(client, "pt");

        await CardAsync(client, account, token, "Padaria Estrela");
        await CaughtUpAsync(client, account, token);

        var typo = await FindAsync(client, account, token, "padria");
        typo.Match.ShouldBe(StatementSearchMatches.Fuzzy);
        typo.Items.Single().Merchant.ShouldBe("Padaria Estrela");

        (await FindAsync(client, account, token, "estrela")).Match.ShouldBe(StatementSearchMatches.FullText);
        var nothing = await FindAsync(client, account, token, "xyzzy");
        nothing.Match.ShouldBe(StatementSearchMatches.None);
        nothing.Items.ShouldBeEmpty();
    }

    [RequiresInfraFact(5432)]
    public async Task Another_tenant_and_another_customer_get_404_and_never_see_the_lines()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var (_, account, token) = await OpenAsync(client, "pt");
        var (_, neighbour, neighbourToken) = await OpenAsync(client, "pt");
        await CardAsync(client, account, token, "Padaria Estrela");
        await CardAsync(client, neighbour, neighbourToken, "Padaria Estrela");
        await CaughtUpAsync(client, account, token);
        await CaughtUpAsync(client, neighbour, neighbourToken);

        var stranger = Guid.NewGuid();
        foreach (var other in new[] { Token(stranger, "en"), neighbourToken, Token(stranger, "pt") })
        {
            var response = await SearchAsync(client, account, other, "q=padaria");
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await TitleAsync(response)).ShouldBe("aggregate.not_found");
        }

        var missing = await SearchAsync(client, Guid.NewGuid(), token, "q=padaria");
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await FindAsync(client, account, token, "padaria")).Items.ShouldAllBe(i => i.Id.StartsWith(account.ToString(), StringComparison.Ordinal));

        var store = host.Services.GetRequiredService<IStatementSearchStore>();
        var crossTenant = await store.SearchAsync(new StatementSearchQuery("en", account, SearchConfigs.Portuguese, "padaria", SearchMode.FullText, 0, 10), default);
        crossTenant.ShouldBeEmpty();
    }

    [RequiresInfraFact(5432)]
    public async Task Pages_cover_every_match_once_in_rank_order_and_the_inputs_are_bounded()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var (_, account, token) = await OpenAsync(client, "pt");
        for (var i = 0; i < 23; i++)
        {
            await CardAsync(client, account, token, "Mercado Central", $"compra {i}");
        }

        await CaughtUpAsync(client, account, token);

        var seen = new List<string>();
        int? offset = 0;
        var pages = 0;
        while (offset is { } next)
        {
            var page = await FindAsync(client, account, token, "mercado", $"&limit=10&offset={next}");
            page.Limit.ShouldBe(10);
            page.Offset.ShouldBe(next);
            seen.AddRange(page.Items.Select(i => i.Id));
            offset = page.NextOffset;
            pages++;
        }

        pages.ShouldBe(3);
        seen.Count.ShouldBe(23);
        seen.Distinct().Count().ShouldBe(23);

        var whole = await FindAsync(client, account, token, "mercado", "&limit=50");
        whole.Items.Select(i => i.Id).ShouldBe(seen);
        whole.NextOffset.ShouldBeNull();

        foreach (var (query, title) in new[]
        {
            ("q=", "search.invalid_query"), ("q=%20%20", "search.invalid_query"), ($"q={new string('a', 101)}", "search.invalid_query"),
            ("limit=5", "search.invalid_query"), ("q=mercado&limit=0", "search.invalid_limit"), ("q=mercado&limit=51", "search.invalid_limit"),
            ("q=mercado&offset=-1", "search.invalid_offset"), ("q=mercado&offset=1001", "search.invalid_offset"),
        })
        {
            var response = await SearchAsync(client, account, token, query);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, query);
            (await TitleAsync(response)).ShouldBe(title, query);
        }
    }

    [RequiresInfraFact(5432)]
    public async Task A_rebuild_by_replay_gives_back_the_same_results()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var (_, account, token) = await OpenAsync(client, "pt");
        await CardAsync(client, account, token, "Padaria Estrela", "lanche da tarde");
        await DepositAsync(client, account, token, "reembolso padaria");
        await CaughtUpAsync(client, account, token);
        var before = await FindAsync(client, account, token, "padaria");

        await host.Services.GetRequiredService<IProjectionRebuilder>().RebuildAsync(StatementSearchProjection.ProjectionName, default);
        await CaughtUpAsync(client, account, token);

        var after = await FindAsync(client, account, token, "padaria");
        after.Items.ShouldBe(before.Items);
    }

    [Fact]
    public async Task Without_postgres_the_endpoint_says_search_is_unavailable()
    {
        await using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Auth:SigningKey", Settings.SigningKey).UseSetting("Kafka:BootstrapServers", string.Empty));
        using var client = host.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder, "br");
        var opened = await client.SendAsync(Request(HttpMethod.Post, "/accounts", token, new OpenAccountRequest(holder, "BRL")));
        var account = (await opened.Content.ReadFromJsonAsync<AccountResponse>())!;

        var response = await SearchAsync(client, account.AccountId, token, "q=padaria");

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await TitleAsync(response)).ShouldBe("search.unavailable");
    }

    /// <summary>
    /// Forty thousand lines across many tenants and accounts, one account holding twenty thousand of them. With statistics in place the
    /// planner must answer the search through the composite GIN index, never a sequential scan.
    /// </summary>
    [RequiresInfraFact(5432)]
    public async Task The_search_query_uses_the_composite_gin_index_not_a_sequential_scan()
    {
        await using var dataSource = NpgsqlDataSource.Create(await NewDatabaseAsync());
        await PostgresStatementSearchStore.EnsureAsync(dataSource, default);
        var big = Guid.NewGuid();
        await using (var seed = dataSource.CreateCommand("""
            INSERT INTO statement_search_lines (tenant_id, account_id, revision, kind, event_type, amount, at, reference, merchant, config, fuzzy)
            SELECT 't' || (g % 50), ('00000000-0000-4000-8000-' || lpad((g % 500)::text, 12, '0'))::uuid, g, 'card-purchase',
                   'CardPurchaseAuthorized', -10, now(), 'compra ' || (g % 997),
                   CASE WHEN g % 400 = 0 THEN 'Padaria Estrela' ELSE 'Loja ' || (g % 3001) END, 'lab_portuguese', 'loja ' || (g % 3001)
            FROM generate_series(1, 20000) g;
            INSERT INTO statement_search_lines (tenant_id, account_id, revision, kind, event_type, amount, at, reference, merchant, config, fuzzy)
            SELECT 'pt', @big, g, 'card-purchase', 'CardPurchaseAuthorized', -10, now(), 'compra ' || (g % 997),
                   CASE WHEN g % 400 = 0 THEN 'Padaria Estrela' ELSE 'Loja ' || (g % 3001) END, 'lab_portuguese', 'loja ' || (g % 3001)
            FROM generate_series(1, 20000) g;
            ANALYZE statement_search_lines;
            """))
        {
            seed.Parameters.AddWithValue("big", big);
            await seed.ExecuteNonQueryAsync();
        }

        var plan = new StringBuilder();
        await using (var explain = dataSource.CreateCommand("EXPLAIN " + PostgresStatementSearchStore.FullTextSql))
        {
            explain.Parameters.AddWithValue("tenant", "pt");
            explain.Parameters.AddWithValue("account", big);
            explain.Parameters.AddWithValue("config", SearchConfigs.Portuguese);
            explain.Parameters.AddWithValue("text", "padaria");
            explain.Parameters.AddWithValue("take", 21);
            explain.Parameters.AddWithValue("offset", 0);
            await using var reader = await explain.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                plan.AppendLine(reader.GetString(0));
            }
        }

        var text = plan.ToString();
        text.ShouldContain("ix_statement_search_document", customMessage: text);
        text.ShouldNotContain("Seq Scan", customMessage: text);

        var hits = await new PostgresStatementSearchStore(dataSource).SearchAsync(
            new StatementSearchQuery("pt", big, SearchConfigs.Portuguese, "padaria", SearchMode.FullText, 0, 100), default);
        hits.Count.ShouldBe(50);
        hits.ShouldAllBe(h => h.Line.TenantId == "pt" && h.Line.AccountId == big);
    }
}
