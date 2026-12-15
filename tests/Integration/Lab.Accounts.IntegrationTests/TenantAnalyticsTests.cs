using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Accounts.Infrastructure;
using Lab.Auth;
using Lab.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// The tenant analytics read model on a real Postgres, written by the projection and read through GET /tenant-admin/analytics. Each test gets
/// its own database, so the counts are exactly the movements the test made.
/// </summary>
public sealed class TenantAnalyticsTests
{
    private const string Admin = "Host=localhost;Username=lab;Password=lab;Database=ledger";
    private const string AdminKey = "analytics-test-admin-key";
    private const string Zone = "America/Sao_Paulo";

    private static readonly AuthSettings Settings = new(new string('s', 48));

    private static async Task<string> NewDatabaseAsync()
    {
        var name = "lab_analytics_" + Guid.NewGuid().ToString("N")[..10];
        await using var admin = NpgsqlDataSource.Create(Admin);
        await using var create = admin.CreateCommand($"CREATE DATABASE {name}");
        await create.ExecuteNonQueryAsync();
        return $"Host=localhost;Username=lab;Password=lab;Database={name}";
    }

    private static WebApplicationFactory<Program> NewHost(string connection) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Auth:SigningKey", Settings.SigningKey)
            .UseSetting("Admin:ApiKey", AdminKey)
            .UseSetting("Kafka:BootstrapServers", string.Empty)
            .UseSetting("Analytics:ConnectionString", connection));

    private static string Token(string role, string? tenant, Guid? subject = null) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue((subject ?? Guid.NewGuid()).ToString(), role, TimeSpan.FromMinutes(10), tenant).Value;

    private static HttpRequestMessage Request(HttpMethod method, string url, string? token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (method == HttpMethod.Post)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        }

        return request;
    }

    private static async Task PostAsync(HttpClient client, string url, string token, object body)
    {
        var response = await client.SendAsync(Request(HttpMethod.Post, url, token, body));
        response.IsSuccessStatusCode.ShouldBeTrue($"{url} answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task<(Guid Account, string Token)> OpenAsync(HttpClient client, string tenant, string currency)
    {
        var holder = Guid.NewGuid();
        var token = Token(LabRoles.Customer, tenant, holder);
        var response = await client.SendAsync(Request(HttpMethod.Post, "/accounts", token, new OpenAccountRequest(holder, currency)));
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return ((await response.Content.ReadFromJsonAsync<AccountResponse>())!.AccountId, token);
    }

    private static Task<HttpResponseMessage> AnalyticsAsync(HttpClient client, string? token, string query = "") =>
        client.SendAsync(Request(HttpMethod.Get, $"/tenant-admin/analytics{query}", token));

    private static async Task<TenantAnalyticsResponse> SeriesAsync(HttpClient client, string tenant, string query = "")
    {
        var response = await AnalyticsAsync(client, Token(LabRoles.Admin, tenant), query);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<TenantAnalyticsResponse>())!;
    }

    private static long Count(TenantAnalyticsResponse series) => series.Totals.Sum(t => t.Count);

    private static Task<TenantAnalyticsResponse> SettledAsync(HttpClient client, string tenant, long expected, string query = "") =>
        Eventually.AsyncValue(async () => await SeriesAsync(client, tenant, query) is var s && Count(s) == expected ? s : null);

    private static AnalyticsMovementResponse This(TenantAnalyticsResponse series, string type) =>
        series.Weeks[^1].Movements.Single(m => m.Type == type);

    [RequiresInfraFact(5432)]
    public async Task A_tenant_admin_reads_the_weekly_totals_in_minor_units_and_only_of_its_own_tenant()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var (uk, ukToken) = await OpenAsync(client, "uk", "GBP");
        var (us, usToken) = await OpenAsync(client, "us", "USD");

        await PostAsync(client, $"/accounts/{uk}/deposits", ukToken, new MoneyRequest(100.25m));
        await PostAsync(client, $"/accounts/{uk}/deposits", ukToken, new MoneyRequest(50m));
        await PostAsync(client, $"/accounts/{uk}/withdrawals", ukToken, new MoneyRequest(20m));
        await PostAsync(client, $"/accounts/{uk}/card-purchases", ukToken, new CardPurchaseRequest(9.99m, "Corner Shop"));
        await PostAsync(client, $"/accounts/{us}/deposits", usToken, new MoneyRequest(7m));

        var series = await SettledAsync(client, "uk", 4);

        series.TenantId.ShouldBe("uk");
        series.Currency.ShouldBe("GBP");
        series.TimeZone.ShouldBe("Europe/London");
        series.Exponent.ShouldBe(2);
        series.Weeks.Count.ShouldBe(TenantAnalytics.DefaultWeeks);
        series.Types.ShouldBe(MovementTypes.All);
        This(series, MovementTypes.Deposit).Count.ShouldBe(2);
        This(series, MovementTypes.Deposit).TotalMinor.ShouldBe("15025");
        This(series, MovementTypes.Withdrawal).TotalMinor.ShouldBe("2000");
        This(series, MovementTypes.Card).TotalMinor.ShouldBe("999");
        This(series, MovementTypes.Deposit).PriorTotalMinor.ShouldBe("0");
        This(series, MovementTypes.Deposit).TotalChangeBasisPoints.ShouldBeNull();
        series.Weeks[0].Movements.ShouldAllBe(m => m.Count == 0 && m.TotalMinor == "0");
        series.LastMovementAt.ShouldNotBeNull();

        var other = await SettledAsync(client, "us", 1);
        other.Currency.ShouldBe("USD");
        This(other, MovementTypes.Deposit).TotalMinor.ShouldBe("700");

        var crossed = await SeriesAsync(client, "uk", "?currency=USD");
        Count(crossed).ShouldBe(0);
    }

    [RequiresInfraFact(5432)]
    public async Task Only_an_admin_bound_to_a_tenant_may_read_analytics()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();

        (await AnalyticsAsync(client, null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await AnalyticsAsync(client, Token(LabRoles.Customer, "uk"))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await AnalyticsAsync(client, Token(LabRoles.Operator, "uk"))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await AnalyticsAsync(client, Token(LabRoles.Service, "uk"))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await AnalyticsAsync(client, Token(LabRoles.Service, null))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await AnalyticsAsync(client, Token(LabRoles.Admin, null))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await AnalyticsAsync(client, Token(LabRoles.Admin, "uk"))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [RequiresInfraFact(5432)]
    public async Task The_tenant_comes_from_the_token_and_a_query_cannot_change_it()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var (us, usToken) = await OpenAsync(client, "us", "USD");
        await PostAsync(client, $"/accounts/{us}/deposits", usToken, new MoneyRequest(7m));
        await SettledAsync(client, "us", 1);

        var asked = await SeriesAsync(client, "uk", "?currency=USD&tenant=us&tenantId=us");

        asked.TenantId.ShouldBe("uk");
        Count(asked).ShouldBe(0);
    }

    [RequiresInfraFact(5432)]
    public async Task Bad_inputs_answer_400_with_a_stable_code()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var token = Token(LabRoles.Admin, "uk");

        foreach (var (query, code) in new[]
        {
            ("?currency=XYZ", "analytics.invalid_currency"),
            ("?from=2026-03-01&to=2026-01-01", "analytics.invalid_range"),
            ("?from=2024-01-01&to=2026-01-01", "analytics.range_too_long"),
        })
        {
            var response = await AnalyticsAsync(client, token, query);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).ShouldContain(code);
        }
    }

    [RequiresInfraFact(5432)]
    public async Task A_rebuild_from_the_event_store_gives_back_the_same_series()
    {
        await using var host = NewHost(await NewDatabaseAsync());
        using var client = host.CreateClient();
        var (from, token) = await OpenAsync(client, "uk", "GBP");
        var (to, _) = await OpenAsync(client, "uk", "GBP");
        await PostAsync(client, $"/accounts/{from}/deposits", token, new MoneyRequest(300m));
        await PostAsync(client, $"/accounts/{from}/transfers-out", token, new TransferOutRequest(to, 40m, "t-1:debit"));
        await PostAsync(client, $"/accounts/{to}/deposits", Token(LabRoles.Service, "uk"), new MoneyRequest(40m, "t-1:credit", from));
        var before = await SettledAsync(client, "uk", 3);
        This(before, MovementTypes.TransferOut).TotalMinor.ShouldBe("4000");
        This(before, MovementTypes.TransferIn).TotalMinor.ShouldBe("4000");

        var rebuild = new HttpRequestMessage(HttpMethod.Post, $"/admin/projections/{AccountAnalyticsProjection.ProjectionName}/rebuild");
        rebuild.Headers.Add("X-Admin-Key", AdminKey);
        (await client.SendAsync(rebuild)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var after = await SettledAsync(client, "uk", 3);
        System.Text.Json.JsonSerializer.Serialize(after.Weeks).ShouldBe(System.Text.Json.JsonSerializer.Serialize(before.Weeks));
        System.Text.Json.JsonSerializer.Serialize(after.Totals).ShouldBe(System.Text.Json.JsonSerializer.Serialize(before.Totals));
    }

    [RequiresInfraFact(5432)]
    public async Task The_store_counts_a_redelivered_position_once_and_keeps_currencies_apart()
    {
        await using var data = NpgsqlDataSource.Create(await NewDatabaseAsync());
        var store = new PostgresTenantAnalyticsStore(data);
        var week = IsoWeek.Of(new DateOnly(2026, 1, 6));
        var at = new DateTimeOffset(2026, 1, 6, 12, 0, 0, TimeSpan.Zero);

        await store.ApplyAsync("p", 0, new AnalyticsSource("account-a", "br", "BRL"), null, default);
        await store.ApplyAsync("p", 1, null, new AnalyticsMovement("br", "BRL", Zone, week, MovementTypes.Deposit, 1_000, at), default);
        await store.ApplyAsync("p", 1, null, new AnalyticsMovement("br", "BRL", Zone, week, MovementTypes.Deposit, 1_000, at), default);
        await store.ApplyAsync("p", 2, null, new AnalyticsMovement("br", "USD", Zone, week, MovementTypes.Deposit, 5_000, at), default);
        await store.ApplyAsync("q", 1, null, new AnalyticsMovement("br", "BRL", Zone, week, MovementTypes.Deposit, 300, at), default);

        (await store.GetCheckpointAsync("p", default)).ShouldBe(2);
        (await store.StreamAsync("p", "account-a", default)).ShouldBe(new AnalyticsSource("account-a", "br", "BRL"));
        var brl = (await store.ReadAsync("br", "BRL", Zone, week.Start, week.Start, default)).Single();
        brl.Count.ShouldBe(2);
        brl.TotalMinor.ShouldBe(1_300);
        (await store.ReadAsync("br", "USD", Zone, week.Start, week.Start, default)).Single().TotalMinor.ShouldBe(5_000);

        await store.ResetAsync("q", default);
        (await store.ReadAsync("br", "BRL", Zone, week.Start, week.Start, default)).Single().TotalMinor.ShouldBe(1_000);
        (await store.GetCheckpointAsync("q", default)).ShouldBeNull();
    }
}
