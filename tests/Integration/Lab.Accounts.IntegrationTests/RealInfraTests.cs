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

    private static WebApplicationFactory<Program> NewHost(string database, int snapshotEvery = 50, string? kafkaTopic = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Kafka:BootstrapServers", kafkaTopic is null ? string.Empty : RequiresInfraFactAttribute.KafkaBootstrap)
            .UseSetting("Kafka:Topic", kafkaTopic ?? string.Empty)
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
    public async Task The_journal_balances_reconciles_with_every_balance_and_is_rebuilt_from_the_events()
    {
        var database = NewDatabase();
        await using var host = NewHost(database);
        using var client = host.CreateClient();
        var id = await OpenAsync(client);
        (await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(1000m)))).EnsureSuccessStatusCode();
        (await client.SendAsync(Post($"/accounts/{id}/withdrawals", new MoneyRequest(250m)))).EnsureSuccessStatusCode();
        (await client.SendAsync(Post($"/accounts/{id}/card-purchases", new CardPurchaseRequest(90m, "Padaria Central")))).EnsureSuccessStatusCode();

        var journal = await Eventually.AsyncValue(async () =>
            await GetOrNull<JournalResponse>(client, $"/accounts/{id}/journal") is { Entries.Count: 3 } j ? j : null);
        journal.Entries.ShouldAllBe(e => e.Postings.Sum(p => p.Debit) == e.Postings.Sum(p => p.Credit));

        var denied = await client.GetAsync("/admin/reconciliation");
        var request = new HttpRequestMessage(HttpMethod.Get, "/admin/reconciliation");
        request.Headers.Add("X-Admin-Key", AdminKey);
        var report = (await (await client.SendAsync(request)).Content.ReadFromJsonAsync<ReconciliationResponse>())!;

        denied.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        report.Healthy.ShouldBeTrue();
        report.Debits.ShouldBe(report.Credits);
        report.Divergences.ShouldBeEmpty();
        journal.Entries.SelectMany(e => e.Postings).Where(p => p.Ledger == "2010" && p.AccountId == id).Sum(p => p.Credit - p.Debit).ShouldBe(660m);
        (await client.GetFromJsonAsync<AccountResponse>($"/accounts/{id}/ledger"))!.Balance.ShouldBe(660m);

        var mongo = new MongoClient(RequiresInfraFactAttribute.MongoConnection);
        await mongo.GetDatabase(database).DropCollectionAsync("journal");
        await mongo.GetDatabase(database).DropCollectionAsync("checkpoints");
        var rebuild = new HttpRequestMessage(HttpMethod.Post, "/admin/projections/accounts-journal/rebuild");
        rebuild.Headers.Add("X-Admin-Key", AdminKey);
        (await client.SendAsync(rebuild)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var rebuilt = await Eventually.AsyncValue(async () =>
            await GetOrNull<JournalResponse>(client, $"/accounts/{id}/journal") is { Entries.Count: 3 } j ? j : null);
        rebuilt.Entries.Select(e => e.Kind).ShouldBe(["deposit", "withdrawal", "card-purchase"]);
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

    /// <summary>
    /// Reads the account's messages until <paramref name="expected"/> distinct event ids arrived, or two minutes pass. The publisher is at
    /// least once, so a restart may send an event again with the same id; counting raw messages would let that copy stand in for an event
    /// that has not arrived yet. Copies are dropped here, keeping the first arrival of each id.
    /// </summary>
    private static List<AccountIntegrationEvent> ReadTopic(string topic, Guid account, int expected)
    {
        using var consumer = new Confluent.Kafka.ConsumerBuilder<string?, string>(new Confluent.Kafka.ConsumerConfig
        {
            BootstrapServers = RequiresInfraFactAttribute.KafkaBootstrap,
            GroupId = "e2e-" + Guid.NewGuid().ToString("N")[..8],
            AutoOffsetReset = Confluent.Kafka.AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
        }).Build();
        consumer.Subscribe(topic);

        var found = new List<AccountIntegrationEvent>();
        var seen = new HashSet<Guid>();
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (found.Count < expected && DateTime.UtcNow < deadline)
        {
            var result = consumer.Consume(TimeSpan.FromMilliseconds(500));
            if (result?.Message.Key == account.ToString()
                && System.Text.Json.JsonSerializer.Deserialize<AccountIntegrationEvent>(result.Message.Value, System.Text.Json.JsonSerializerOptions.Web) is { } message
                && seen.Add(message.EventId))
            {
                found.Add(message);
            }
        }

        return found;
    }

    [RequiresInfraFact(2113, 27017, 9092)]
    public async Task The_event_store_is_the_outbox_events_reach_kafka_and_a_restart_resumes_from_the_checkpoint()
    {
        var database = NewDatabase();
        var topic = "lab.test." + Guid.NewGuid().ToString("N")[..10];
        await Lab.Kafka.KafkaTopics.EnsureAsync(RequiresInfraFactAttribute.KafkaBootstrap, topic);
        Guid id;
        Guid[] publishedBeforeRestart;

        await using (var first = NewHost(database, kafkaTopic: topic))
        {
            using var client = first.CreateClient();
            id = await OpenAsync(client);
            (await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(10_000m)))).EnsureSuccessStatusCode();
            var before = ReadTopic(topic, id, expected: 2);
            before.Select(e => e.Type).ShouldBe([AccountEventTypes.Opened, AccountEventTypes.MoneyDeposited]);
            before[1].Data.GetProperty("amount").GetDecimal().ShouldBe(10_000m);
            publishedBeforeRestart = [.. before.Select(e => e.EventId)];
        }

        await using (var second = NewHost(database, kafkaTopic: topic))
        {
            using var client = second.CreateClient();
            (await client.SendAsync(Post($"/accounts/{id}/withdrawals", new MoneyRequest(1_500m)))).EnsureSuccessStatusCode();

            var after = ReadTopic(topic, id, expected: 3);
            after.Select(e => e.Type).ShouldBe(
                [AccountEventTypes.Opened, AccountEventTypes.MoneyDeposited, AccountEventTypes.MoneyWithdrawn], ignoreOrder: true);
            publishedBeforeRestart.ShouldBeSubsetOf(after.Select(e => e.EventId));
            after.Select(e => e.Version).Order().ShouldBe([0L, 1L, 2L]);
        }

        await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(database);
        await Lab.Kafka.KafkaTopics.DeleteAsync(RequiresInfraFactAttribute.KafkaBootstrap, topic);
    }

    private static Dictionary<string, string?> ReadCorrelations(string topic, Guid account, int expected)
    {
        using var consumer = new Confluent.Kafka.ConsumerBuilder<string?, string>(new Confluent.Kafka.ConsumerConfig
        {
            BootstrapServers = RequiresInfraFactAttribute.KafkaBootstrap,
            GroupId = "e2e-" + Guid.NewGuid().ToString("N")[..8],
            AutoOffsetReset = Confluent.Kafka.AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
            AllowAutoCreateTopics = false,
        }).Build();
        consumer.Subscribe(topic);

        var found = new Dictionary<string, string?>();
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (found.Count < expected && DateTime.UtcNow < deadline)
        {
            var result = consumer.Consume(TimeSpan.FromMilliseconds(500));
            if (result?.Message.Key == account.ToString())
            {
                var type = System.Text.Encoding.UTF8.GetString(result.Message.Headers.GetLastBytes("type"));
                found[type] = result.Message.Headers.TryGetLastBytes("correlation-id", out var bytes)
                    ? System.Text.Encoding.UTF8.GetString(bytes)
                    : null;
            }
        }

        return found;
    }

    [RequiresInfraFact(2113, 27017, 9092)]
    public async Task The_correlation_id_of_the_request_travels_from_the_event_store_into_the_kafka_header()
    {
        var database = NewDatabase();
        var topic = "lab.test." + Guid.NewGuid().ToString("N")[..10];
        await Lab.Kafka.KafkaTopics.EnsureAsync(RequiresInfraFactAttribute.KafkaBootstrap, topic);
        try
        {
            await using var host = NewHost(database, kafkaTopic: topic);
            using var client = host.CreateClient();
            var id = await OpenAsync(client);
            var deposit = Post($"/accounts/{id}/deposits", new MoneyRequest(10m));
            deposit.Headers.Add("X-Correlation-Id", "corr-acct-1");
            (await client.SendAsync(deposit)).EnsureSuccessStatusCode();

            var correlations = ReadCorrelations(topic, id, expected: 2);

            correlations[AccountEventTypes.MoneyDeposited].ShouldBe("corr-acct-1");
            correlations[AccountEventTypes.Opened].ShouldNotBeNullOrEmpty();
            correlations[AccountEventTypes.Opened].ShouldNotBe("corr-acct-1");
        }
        finally
        {
            await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(database);
            await Lab.Kafka.KafkaTopics.DeleteAsync(RequiresInfraFactAttribute.KafkaBootstrap, topic);
        }
    }

    [RequiresInfraFact(2113, 27017)]
    public async Task A_stream_written_with_decimal_amounts_replays_from_eventstoredb_through_the_upcasters_and_only_exact_amounts_get_in_afterwards()
    {
        var database = NewDatabase();
        var id = Guid.CreateVersion7();
        (string Type, string Json)[] stored =
        [
            ("account.opened.v1", $$"""{"eventId":"{{Guid.CreateVersion7()}}","occurredAt":"2025-01-01T09:00:00+00:00","accountId":"{{id}}","holderId":"{{Guid.CreateVersion7()}}","currency":"BRL","tenantId":"default"}"""),
            ("account.money-deposited.v1", $$"""{"eventId":"{{Guid.CreateVersion7()}}","occurredAt":"2025-01-02T09:00:00+00:00","amount":250.5,"reference":"pix-1"}"""),
            ("account.money-deposited.v2", $$"""{"eventId":"{{Guid.CreateVersion7()}}","occurredAt":"2025-01-03T09:00:00+00:00","amount":0.05,"reference":"legacy-cents","channel":"api","counterpartyAccountId":null}"""),
            ("account.money-withdrawn.v1", $$"""{"eventId":"{{Guid.CreateVersion7()}}","occurredAt":"2025-01-04T09:00:00+00:00","amount":50.25,"reference":null}"""),
            ("account.card-purchase-authorized.v1", $$"""{"eventId":"{{Guid.CreateVersion7()}}","occurredAt":"2025-01-06T09:00:00+00:00","amount":0.25,"merchant":"Bakery","reference":null}"""),
        ];
        await using (var raw = new EventStore.Client.EventStoreClient(EventStore.Client.EventStoreClientSettings.Create(RequiresInfraFactAttribute.EventStoreConnection)))
        {
            await raw.AppendToStreamAsync(
                $"account-{id}", EventStore.Client.StreamState.NoStream,
                stored.Select(e => new EventStore.Client.EventData(EventStore.Client.Uuid.NewUuid(), e.Type, System.Text.Encoding.UTF8.GetBytes(e.Json), "{}"u8.ToArray())));
        }

        try
        {
            await using var host = NewHost(database);
            using var client = host.CreateClient();

            var replayed = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{id}/ledger");
            replayed!.Balance.ShouldBe(200.05m);
            replayed.Version.ShouldBe(4);

            var tooFine = await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(0.001m)));
            tooFine.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await tooFine.Content.ReadAsStringAsync()).ShouldContain("money.too_many_decimals");

            var exact = await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(9.99m)));
            exact.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await exact.Content.ReadFromJsonAsync<AccountResponse>())!.Balance.ShouldBe(210.04m);

            var read = await Eventually.AsyncValue(async () =>
                await GetOrNull<AccountResponse>(client, $"/accounts/{id}") is { Version: 5 } r ? r : null);
            read.Balance.ShouldBe(210.04m);
        }
        finally
        {
            await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(database);
        }
    }

    [RequiresInfraFact(2113, 27017)]
    public async Task Unsupported_currencies_sub_unit_amounts_and_transfers_between_currencies_are_refused_over_http_with_the_real_store()
    {
        var database = NewDatabase();
        try
        {
            await using var host = NewHost(database);
            using var client = host.CreateClient();

            var unknown = await client.SendAsync(Post("/accounts", new OpenAccountRequest(Guid.NewGuid(), "XYZ")));
            unknown.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

            var brl = await OpenAsync(client);
            var yen = await client.SendAsync(Post("/accounts", new OpenAccountRequest(Guid.NewGuid(), "jpy")));
            yen.StatusCode.ShouldBe(HttpStatusCode.Created);
            var jpy = (await yen.Content.ReadFromJsonAsync<AccountResponse>())!;
            jpy.Currency.ShouldBe("JPY");

            (await client.SendAsync(Post($"/accounts/{jpy.AccountId}/deposits", new MoneyRequest(1.5m)))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await client.SendAsync(Post($"/accounts/{jpy.AccountId}/deposits", new MoneyRequest(1500m)))).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await client.SendAsync(Post($"/accounts/{brl}/deposits", new MoneyRequest(100m)))).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await client.SendAsync(Post($"/accounts/{brl}/withdrawals", new MoneyRequest(0.001m)))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

            var mixed = await client.SendAsync(Post($"/accounts/{brl}/transfers-out", new TransferOutRequest(jpy.AccountId, 10m, "mix-1"), "mix-1"));
            mixed.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
            (await mixed.Content.ReadAsStringAsync()).ShouldContain("account.currency_mismatch");

            (await client.GetFromJsonAsync<AccountResponse>($"/accounts/{brl}/ledger"))!.Balance.ShouldBe(100m);
            (await client.GetFromJsonAsync<AccountResponse>($"/accounts/{jpy.AccountId}/ledger"))!.Balance.ShouldBe(1500m);
        }
        finally
        {
            await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(database);
        }
    }
}
