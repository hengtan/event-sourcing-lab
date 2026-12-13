using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Accounts.Contracts;
using Lab.Auth;
using Lab.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using MongoDB.Driver;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// The tenant feed over EventStoreDB and MongoDB for real. Each test gets its own database and its own two tenants, so the
/// shared event store's history from other runs never lands in these feeds.
/// </summary>
public sealed class TenantEventFeedTests
{
    private const string AdminKey = "test-admin-key";

    private static readonly AuthSettings Settings = new(new string('s', 48));

    private sealed record Tenants(string A, string B);

    private static Tenants NewTenants() => new("ta" + Guid.NewGuid().ToString("N")[..10], "tb" + Guid.NewGuid().ToString("N")[..10]);

    private static WebApplicationFactory<Program> NewHost(string database, Tenants tenants) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Auth:SigningKey", Settings.SigningKey)
            .UseSetting("EventStore:Provider", "EventStoreDb")
            .UseSetting("EventStore:ConnectionString", RequiresInfraFactAttribute.EventStoreConnection)
            .UseSetting("Mongo:ConnectionString", RequiresInfraFactAttribute.MongoConnection)
            .UseSetting("Mongo:Database", database)
            .UseSetting("Kafka:BootstrapServers", string.Empty)
            .UseSetting("Admin:ApiKey", AdminKey)
            .UseSetting($"Tenants:{tenants.A}:Settings:Name", "Tenant A")
            .UseSetting($"Tenants:{tenants.B}:Settings:Name", "Tenant B"));

    private static string NewDatabase() => "lab_test_" + Guid.NewGuid().ToString("N")[..12];

    private static string Token(string subject, string role, string? tenant) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, TimeSpan.FromMinutes(10), tenant).Value;

    private static HttpRequestMessage Request(HttpMethod method, string url, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (method == HttpMethod.Post)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        }

        return request;
    }

    private static async Task<AccountResponse> WriteAsync(HttpClient client, string url, string token, object body)
    {
        var response = await client.SendAsync(Request(HttpMethod.Post, url, token, body));
        response.IsSuccessStatusCode.ShouldBeTrue($"{url} answered {(int)response.StatusCode}");
        return (await response.Content.ReadFromJsonAsync<AccountResponse>())!;
    }

    private static Task<AccountResponse> OpenAsync(HttpClient client, string token) =>
        WriteAsync(client, "/accounts", token, new OpenAccountRequest(Guid.NewGuid(), "BRL"));

    private static async Task<HttpResponseMessage> FeedAsync(HttpClient client, string token, string? after = null, int? limit = null)
    {
        var query = new List<string>();
        if (after is not null)
        {
            query.Add("after=" + Uri.EscapeDataString(after));
        }

        if (limit is not null)
        {
            query.Add($"limit={limit}");
        }

        return await client.SendAsync(Request(HttpMethod.Get, "/v1/events" + (query.Count > 0 ? "?" + string.Join('&', query) : string.Empty), token));
    }

    private static async Task<TenantEventPageResponse> PageAsync(HttpClient client, string token, string? after, int limit)
    {
        var response = await FeedAsync(client, token, after, limit);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<TenantEventPageResponse>())!;
    }

    private static async Task<List<TenantEventResponse>> DrainAsync(HttpClient client, string token, int limit, string? after = null)
    {
        var all = new List<TenantEventResponse>();
        for (var pages = 0; pages < 1_000; pages++)
        {
            var page = await PageAsync(client, token, after, limit);
            page.Events.Count.ShouldBeLessThanOrEqualTo(limit);
            all.AddRange(page.Events);
            after = page.Next;
            if (!page.HasMore)
            {
                return all;
            }
        }

        throw new InvalidOperationException("The feed never ended.");
    }

    private static async Task<string> TitleAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString()!;

    [RequiresInfraFact(2113, 27017)]
    public async Task Paging_while_money_moves_returns_every_event_of_the_tenant_once_in_write_order_and_nothing_of_another()
    {
        var database = NewDatabase();
        var tenants = NewTenants();
        await using var host = NewHost(database, tenants);
        using var client = host.CreateClient();
        var serviceA = Token("integrator-a", LabRoles.Service, tenants.A);
        var serviceB = Token("integrator-b", LabRoles.Service, tenants.B);

        var written = new List<(Guid Account, long Version)>();
        var a1 = await OpenAsync(client, serviceA);
        var a2 = await OpenAsync(client, serviceA);
        var b1 = await OpenAsync(client, serviceB);
        written.Add((a1.AccountId, a1.Version));
        written.Add((a2.AccountId, a2.Version));

        var writer = Task.Run(async () =>
        {
            for (var i = 1; i <= 60; i++)
            {
                var target = i % 2 == 0 ? a1.AccountId : a2.AccountId;
                var a = await WriteAsync(client, $"/accounts/{target}/deposits", serviceA, new MoneyRequest(i));
                lock (written)
                {
                    written.Add((a.AccountId, a.Version));
                }

                await WriteAsync(client, $"/accounts/{b1.AccountId}/deposits", serviceB, new MoneyRequest(i));
            }
        });

        var collected = new List<TenantEventResponse>();
        string? cursor = null;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
        while (!(writer.IsCompleted && collected.Count >= 62) && DateTimeOffset.UtcNow < deadline)
        {
            var page = await PageAsync(client, serviceA, cursor, 5);
            collected.AddRange(page.Events);
            cursor = page.Next;
            if (!page.HasMore)
            {
                await Task.Delay(50);
            }
        }

        await writer;
        collected.Select(e => (e.AccountId, e.Version)).ShouldBe(written);
        collected.Select(e => e.EventId).Distinct().Count().ShouldBe(collected.Count);
        collected.Select(e => e.Cursor).Distinct().Count().ShouldBe(collected.Count);
        collected.ShouldAllBe(e => e.Type.StartsWith("account.", StringComparison.Ordinal));

        var bEvents = await Eventually.AsyncValue(async () =>
            await DrainAsync(client, serviceB, 500) is { Count: 61 } list ? list : null);
        bEvents.ShouldAllBe(e => e.AccountId == b1.AccountId);
        bEvents.Select(e => e.EventId).ShouldNotContain(id => collected.Select(c => c.EventId).Contains(id));

        await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(database);
    }

    [RequiresInfraFact(2113, 27017)]
    public async Task Resuming_from_a_cursor_replays_the_rest_and_a_rebuild_keeps_every_cursor_and_id()
    {
        var database = NewDatabase();
        var tenants = NewTenants();
        await using var host = NewHost(database, tenants);
        using var client = host.CreateClient();
        var service = Token("integrator-a", LabRoles.Service, tenants.A);
        var account = await OpenAsync(client, service);
        for (var i = 1; i <= 20; i++)
        {
            await WriteAsync(client, $"/accounts/{account.AccountId}/deposits", service, new MoneyRequest(i));
        }

        var before = await Eventually.AsyncValue(async () => await DrainAsync(client, service, 6) is { Count: 21 } list ? list : null);
        var resumed = await DrainAsync(client, service, 6, before[9].Cursor);
        resumed.Select(e => (e.Cursor, e.EventId)).ShouldBe(before.Skip(10).Select(e => (e.Cursor, e.EventId)));

        var rebuild = new HttpRequestMessage(HttpMethod.Post, "/admin/projections/accounts-tenant-feed/rebuild");
        rebuild.Headers.Add("X-Admin-Key", AdminKey);
        (await client.SendAsync(rebuild)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var after = await Eventually.AsyncValue(async () => await DrainAsync(client, service, 50) is { Count: 21 } list ? list : null);

        after.Select(e => (e.Cursor, e.EventId)).ShouldBe(before.Select(e => (e.Cursor, e.EventId)));
        await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(database);
    }

    [RequiresInfraFact(2113, 27017)]
    public async Task Only_a_caller_bound_to_the_tenant_reads_its_feed_and_a_bad_or_foreign_cursor_is_a_400()
    {
        var database = NewDatabase();
        var tenants = NewTenants();
        await using var host = NewHost(database, tenants);
        using var client = host.CreateClient();
        var serviceA = Token("integrator-a", LabRoles.Service, tenants.A);
        var serviceB = Token("integrator-b", LabRoles.Service, tenants.B);
        var account = await OpenAsync(client, serviceB);
        await WriteAsync(client, $"/accounts/{account.AccountId}/deposits", serviceB, new MoneyRequest(5m));
        var bPage = await Eventually.AsyncValue(async () => await PageAsync(client, serviceB, null, 10) is { Events.Count: 2 } p ? p : null);

        var foreign = await FeedAsync(client, serviceA, bPage.Events[0].Cursor);
        var malformed = await FeedAsync(client, serviceA, "not-a-cursor");
        var tooMany = await FeedAsync(client, serviceA, limit: 501);
        var none = await FeedAsync(client, serviceA, limit: 0);
        var customer = await FeedAsync(client, Token(Guid.NewGuid().ToString(), LabRoles.Customer, tenants.B));
        var platform = await FeedAsync(client, Token("tools", LabRoles.Service, null));
        var unknown = await FeedAsync(client, Token("integrator-x", LabRoles.Service, "nowhere"));
        var anonymous = await client.GetAsync("/v1/events");
        var staff = await FeedAsync(client, Token("ops-b", LabRoles.Operator, tenants.B));
        var aPage = await PageAsync(client, serviceA, null, 10);

        foreign.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await TitleAsync(foreign)).ShouldBe("events.invalid_cursor");
        malformed.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await TitleAsync(malformed)).ShouldBe("events.invalid_cursor");
        tooMany.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await TitleAsync(tooMany)).ShouldBe("events.invalid_limit");
        none.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        customer.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await TitleAsync(customer)).ShouldBe("events.forbidden");
        platform.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        unknown.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await TitleAsync(unknown)).ShouldBe("tenant.unknown");
        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        staff.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await staff.Content.ReadFromJsonAsync<TenantEventPageResponse>())!.Events.Count.ShouldBe(2);
        aPage.Events.ShouldBeEmpty();
        aPage.Next.ShouldBeNull();
        await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(database);
    }

    [RequiresInfraFact(2113, 27017)]
    public async Task A_feed_item_carries_the_broker_envelope_and_no_more()
    {
        var database = NewDatabase();
        var tenants = NewTenants();
        await using var host = NewHost(database, tenants);
        using var client = host.CreateClient();
        var service = Token("integrator-a", LabRoles.Service, tenants.A);
        var account = await OpenAsync(client, service);
        await WriteAsync(client, $"/accounts/{account.AccountId}/deposits", service, new MoneyRequest(100m));
        await WriteAsync(client, $"/accounts/{account.AccountId}/card-purchases", service, new CardPurchaseRequest(12m, "Corner Shop", "order-1"));

        using var response = await Eventually.AsyncValue(async () =>
        {
            var r = await FeedAsync(client, service);
            var body = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            return body.RootElement.GetProperty("events").GetArrayLength() == 3 ? body : null;
        });
        var events = response.RootElement.GetProperty("events");
        var purchase = events[2];

        purchase.EnumerateObject().Select(p => p.Name).Order().ShouldBe(["accountId", "cursor", "data", "eventId", "occurredAt", "type", "version"]);
        purchase.GetProperty("type").GetString().ShouldBe(AccountEventTypes.CardPurchaseAuthorized);
        purchase.GetProperty("data").EnumerateObject().Select(p => p.Name).Order().ShouldBe(["amount", "merchant", "reference"]);
        events[0].GetProperty("data").EnumerateObject().Select(p => p.Name).Order().ShouldBe(["currency", "holderId"]);
        await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(database);
    }
}
