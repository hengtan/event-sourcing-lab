using System.Net;
using System.Net.Http.Json;
using Lab.Accounts.Contracts;
using Lab.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using MongoDB.Driver;

namespace Lab.Accounts.IntegrationTests;

/// <summary>EventStoreDB + MongoDB for real. Each test gets its own Mongo database, so runs never collide.</summary>
public class RealInfraTests
{
    private const string AdminKey = "test-admin-key";

    private static WebApplicationFactory<Program> NewHost(string database, int snapshotEvery = 50) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("EventStore:Provider", "EventStoreDb")
            .UseSetting("EventStore:ConnectionString", RequiresInfraFactAttribute.EventStoreConnection)
            .UseSetting("Mongo:ConnectionString", RequiresInfraFactAttribute.MongoConnection)
            .UseSetting("Mongo:Database", database)
            .UseSetting("Snapshots:Every", snapshotEvery.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .UseSetting("Admin:ApiKey", AdminKey));

    private static async Task<T?> GetOrNull<T>(HttpClient client, string url) where T : class
    {
        var response = await client.GetAsync(url);
        return response.StatusCode == HttpStatusCode.NotFound ? null : await response.Content.ReadFromJsonAsync<T>();
    }

    private static string NewDatabase() => "lab_test_" + Guid.NewGuid().ToString("N")[..12];

    private static HttpRequestMessage Post(string url, object? body, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return request;
    }

    private static async Task<Guid> OpenAsync(HttpClient client)
    {
        var open = await client.SendAsync(Post("/accounts", new OpenAccountRequest(Guid.NewGuid(), "BRL")));
        open.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await open.Content.ReadFromJsonAsync<AccountResponse>())!.AccountId;
    }

    [RequiresInfraFact(2113, 27017)]
    public async Task Writes_flow_through_the_event_store_into_the_mongo_read_model()
    {
        var database = NewDatabase();
        await using var host = NewHost(database);
        using var client = host.CreateClient();
        var id = await OpenAsync(client);

        (await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(10_000m)))).EnsureSuccessStatusCode();
        (await client.SendAsync(Post($"/accounts/{id}/withdrawals", new MoneyRequest(1_500m)))).EnsureSuccessStatusCode();

        var read = await Eventually.AsyncValue(async () =>
            await GetOrNull<AccountResponse>(client, $"/accounts/{id}") is { Version: 2 } r ? r : null);
        var statement = await client.GetFromJsonAsync<StatementResponse>($"/accounts/{id}/statement");

        read.Balance.ShouldBe(8_500m);
        statement!.Lines.Select(l => l.Kind).ShouldBe(["account-opened", "deposit", "withdrawal"]);

        var raw = new MongoClient(RequiresInfraFactAttribute.MongoConnection).GetDatabase(database);
        (await raw.GetCollection<MongoDB.Bson.BsonDocument>("accounts").CountDocumentsAsync(Builders<MongoDB.Bson.BsonDocument>.Filter.Eq("_id", id.ToString()))).ShouldBe(1);
        await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(database);
    }

    [RequiresInfraFact(2113, 27017)]
    public async Task Idempotency_survives_a_restart_because_it_is_durable()
    {
        var database = NewDatabase();
        var key = Guid.NewGuid().ToString();
        Guid id;

        await using (var first = NewHost(database))
        {
            using var client = first.CreateClient();
            id = await OpenAsync(client);
            (await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(100m), key))).EnsureSuccessStatusCode();
        }

        await using var second = NewHost(database);
        using var again = second.CreateClient();
        (await again.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(100m), key))).EnsureSuccessStatusCode();

        (await again.GetFromJsonAsync<AccountResponse>($"/accounts/{id}/ledger"))!.Balance.ShouldBe(100m);
        await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(database);
    }

    [RequiresInfraFact(2113, 27017)]
    public async Task Deleting_the_read_model_and_rebuilding_restores_it_from_the_event_store()
    {
        var database = NewDatabase();
        await using var host = NewHost(database);
        using var client = host.CreateClient();
        var id = await OpenAsync(client);
        (await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(700m)))).EnsureSuccessStatusCode();
        await Eventually.AsyncValue(async () => await GetOrNull<AccountResponse>(client, $"/accounts/{id}") is { Version: 1 } r ? r : null);

        var mongo = new MongoClient(RequiresInfraFactAttribute.MongoConnection);
        await mongo.GetDatabase(database).DropCollectionAsync("accounts");
        await mongo.GetDatabase(database).DropCollectionAsync("checkpoints");

        var unauthorized = await client.PostAsync("/admin/projections/accounts-read-model/rebuild", null);
        var rebuild = new HttpRequestMessage(HttpMethod.Post, "/admin/projections/accounts-read-model/rebuild");
        rebuild.Headers.Add("X-Admin-Key", AdminKey);
        var accepted = await client.SendAsync(rebuild);

        var restored = await Eventually.AsyncValue(async () =>
            await GetOrNull<AccountResponse>(client, $"/accounts/{id}") is { Version: 1 } r ? r : null);

        unauthorized.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        restored.Balance.ShouldBe(700m);
        await mongo.DropDatabaseAsync(database);
    }

    [RequiresInfraFact(2113, 27017)]
    public async Task Snapshot_stream_appears_in_the_event_store_and_loads_stay_correct()
    {
        var database = NewDatabase();
        await using var host = NewHost(database, snapshotEvery: 3);
        using var client = host.CreateClient();
        var id = await OpenAsync(client);
        for (var i = 0; i < 4; i++)
        {
            (await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(10m)))).EnsureSuccessStatusCode();
        }

        using var http = new HttpClient();
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        var snapshot = await http.GetAsync($"http://localhost:2113/streams/snapshot-account-{id}/head/backward/1?embed=body");
        var after = await client.SendAsync(Post($"/accounts/{id}/withdrawals", new MoneyRequest(5m)));

        snapshot.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await snapshot.Content.ReadAsStringAsync()).ShouldContain("snapshot.v1");
        (await after.Content.ReadFromJsonAsync<AccountResponse>())!.Balance.ShouldBe(35m);
        await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(database);
    }
}
