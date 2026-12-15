using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Lab.Accounts.Application;
using Lab.Accounts.Infrastructure;
using Lab.Auth;
using Lab.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// What the route and the Postgres store do with the tenant's time zone and with totals past 2^53. The route tests seed the in-memory store
/// directly, so they need no infrastructure; the store test runs on a real Postgres, in a database of its own.
/// </summary>
public sealed class TenantAnalyticsTimeZoneTests
{
    private const string Admin = "Host=localhost;Username=lab;Password=lab;Database=ledger";
    private const long PastJsonSafe = JsonSafe.MaxInteger + 2;

    private static readonly AuthSettings Settings = new(new string('z', 48));

    private static readonly DateTimeOffset At = new(2026, 1, 6, 12, 0, 0, TimeSpan.Zero);

    private static string Token(string tenant) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(Guid.NewGuid().ToString(), LabRoles.Admin, TimeSpan.FromMinutes(10), tenant).Value;

    private static async Task<JsonElement> GetAsync(ITenantAnalyticsStore store, string tenant, string query)
    {
        await using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Auth:SigningKey", Settings.SigningKey)
            .UseSetting("Kafka:BootstrapServers", string.Empty)
            .ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton(store))));
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/tenant-admin/analytics{query}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(tenant));

        var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static JsonElement Deposit(JsonElement movements) =>
        movements.EnumerateArray().Single(m => m.GetProperty("type").GetString() == MovementTypes.Deposit);

    [Fact]
    public async Task Minor_unit_totals_travel_as_exact_strings_even_past_2_to_the_53()
    {
        var store = new InMemoryTenantAnalyticsStore();
        var week = IsoWeek.Of(new DateOnly(2026, 1, 6));
        var prior = IsoWeek.Of(new DateOnly(2025, 1, 7));
        await store.ApplyAsync("p", 1, null, new AnalyticsMovement("br", "BRL", "America/Sao_Paulo", week, MovementTypes.Deposit, PastJsonSafe, At), default);
        await store.ApplyAsync("p", 2, null, new AnalyticsMovement("br", "BRL", "America/Sao_Paulo", prior, MovementTypes.Deposit, 1, At.AddYears(-1)), default);

        var series = await GetAsync(store, "br", "?from=2026-01-05&to=2026-01-11");

        series.GetProperty("timeZone").GetString().ShouldBe("America/Sao_Paulo");
        var deposit = Deposit(series.GetProperty("weeks")[0].GetProperty("movements"));
        deposit.GetProperty("totalMinor").ValueKind.ShouldBe(JsonValueKind.String);
        deposit.GetProperty("totalMinor").GetString().ShouldBe("9007199254740993");
        deposit.GetProperty("priorTotalMinor").GetString().ShouldBe("1");
        deposit.GetProperty("totalDeltaMinor").GetString().ShouldBe("9007199254740992");
        deposit.GetProperty("totalChangeBasisPoints").ValueKind.ShouldBe(JsonValueKind.Null);
        deposit.GetProperty("count").ValueKind.ShouldBe(JsonValueKind.Number);
        Deposit(series.GetProperty("totals")).GetProperty("totalMinor").GetString().ShouldBe("9007199254740993");
    }

    [Fact]
    public async Task The_route_reads_only_the_rows_cut_in_the_tenant_zone()
    {
        var store = new InMemoryTenantAnalyticsStore();
        var week = IsoWeek.Of(new DateOnly(2026, 1, 6));
        await store.ApplyAsync("p", 1, null, new AnalyticsMovement("uk", "GBP", "Europe/London", week, MovementTypes.Deposit, 500, At), default);
        await store.ApplyAsync("p", 2, null, new AnalyticsMovement("uk", "GBP", "UTC", week, MovementTypes.Deposit, 70_000, At), default);

        var series = await GetAsync(store, "uk", "?from=2026-01-05&to=2026-01-11");

        series.GetProperty("timeZone").GetString().ShouldBe("Europe/London");
        Deposit(series.GetProperty("weeks")[0].GetProperty("movements")).GetProperty("totalMinor").GetString().ShouldBe("500");
    }

    [RequiresInfraFact(5432)]
    public async Task The_postgres_store_keeps_time_zones_apart_and_sums_past_2_to_the_53_exactly()
    {
        var name = "lab_analytics_tz_" + Guid.NewGuid().ToString("N")[..10];
        await using (var admin = NpgsqlDataSource.Create(Admin))
        await using (var create = admin.CreateCommand($"CREATE DATABASE {name}"))
        {
            await create.ExecuteNonQueryAsync();
        }

        await using var data = NpgsqlDataSource.Create($"Host=localhost;Username=lab;Password=lab;Database={name}");
        var store = new PostgresTenantAnalyticsStore(data);
        var week = IsoWeek.Of(new DateOnly(2026, 1, 6));

        await store.ApplyAsync("p", 1, null, new AnalyticsMovement("br", "BRL", "America/Sao_Paulo", week, MovementTypes.Deposit, JsonSafe.MaxInteger, At), default);
        await store.ApplyAsync("p", 2, null, new AnalyticsMovement("br", "BRL", "America/Sao_Paulo", week, MovementTypes.Deposit, JsonSafe.MaxInteger, At), default);
        await store.ApplyAsync("p", 3, null, new AnalyticsMovement("br", "BRL", "UTC", week, MovementTypes.Deposit, 7, At.AddDays(1)), default);

        var local = (await store.ReadAsync("br", "BRL", "America/Sao_Paulo", week.Start, week.Start, default)).Single();
        local.TimeZone.ShouldBe("America/Sao_Paulo");
        local.Count.ShouldBe(2);
        local.TotalMinor.ShouldBe(18_014_398_509_481_982);
        (await store.ReadAsync("br", "BRL", "UTC", week.Start, week.Start, default)).Single().TotalMinor.ShouldBe(7);
        (await store.LastMovementAtAsync("br", "BRL", "America/Sao_Paulo", default)).ShouldBe(At);
        (await store.LastMovementAtAsync("br", "BRL", "UTC", default)).ShouldBe(At.AddDays(1));
    }
}
