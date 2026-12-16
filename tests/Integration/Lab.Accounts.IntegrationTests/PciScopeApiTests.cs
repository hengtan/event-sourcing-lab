using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using EventStore.Client;
using Lab.Accounts.Contracts;
using Lab.EventSourcing;
using Lab.SharedKernel;
using Lab.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// The PCI scope over the whole Accounts process (docs/ESCOPO-PCI.md). A customer pushes a card number and track data through the card
/// purchase over HTTP, then makes an ordinary purchase, and the test scans everything that came out: the responses, every log record with
/// its state and scopes, every span with its tags and events, the account's events, and, against the real infrastructure, the raw
/// EventStoreDB stream, every Mongo collection and the Kafka topic. Nothing may carry card data, and the ordinary purchase must be there,
/// so an empty scan cannot pass.
/// </summary>
public sealed class PciScopeApiTests
{
    private const string Pan = "4111111111111111";

    private static readonly (string Merchant, string? Reference)[] Attempts =
    [
        ($"Padaria {Pan}", null),
        ("Padaria Central", "4111 1111 1111 1111"),
        (";4111111111111111=25121010000000000000?", null),
        ("%B5555555555554444^DOE/JOHN^2512101000000000000000000000000?", null),
    ];

    private sealed class CapturingLogs : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Capturing(this, categoryName);

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

        public void Dispose()
        {
        }

        private sealed class Capturing(CapturingLogs owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes.Push(state);

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var line = new StringBuilder($"{category} {formatter(state, exception)} {exception}");
                if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var (key, value) in pairs)
                    {
                        line.Append($" {key}={value}");
                    }
                }

                owner._scopes.ForEachScope((scope, builder) => builder.Append($" scope={scope}"), line);
                owner.Lines.Enqueue(line.ToString());
            }
        }
    }

    private sealed class CapturingSpans : IDisposable
    {
        private readonly ActivityListener _listener;

        public CapturingSpans()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = _ => true,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a => Lines.Enqueue(string.Join(' ',
                    a.DisplayName, string.Join(' ', a.TagObjects.Select(t => $"{t.Key}={t.Value}")),
                    string.Join(' ', a.Events.Select(e => $"{e.Name} {string.Join(' ', e.Tags.Select(t => $"{t.Key}={t.Value}"))}")),
                    string.Join(' ', a.Baggage.Select(b => $"{b.Key}={b.Value}")))),
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public ConcurrentQueue<string> Lines { get; } = new();

        public void Dispose() => _listener.Dispose();
    }

    private static HttpRequestMessage Post(string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    private static async Task<(Guid Account, List<string> Seen)> RunCardFlowAsync(HttpClient client)
    {
        var seen = new List<string>();
        var open = await client.SendAsync(Post("/accounts", new OpenAccountRequest(Guid.NewGuid(), "BRL")));
        open.StatusCode.ShouldBe(HttpStatusCode.Created);
        var account = (await open.Content.ReadFromJsonAsync<AccountResponse>())!.AccountId;
        (await client.SendAsync(Post($"/accounts/{account}/deposits", new MoneyRequest(1_000m)))).EnsureSuccessStatusCode();

        foreach (var (merchant, reference) in Attempts)
        {
            var rejected = await client.SendAsync(Post($"/accounts/{account}/card-purchases", new CardPurchaseRequest(10m, merchant, reference)));
            var body = await rejected.Content.ReadAsStringAsync();
            rejected.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            JsonDocument.Parse(body).RootElement.GetProperty("title").GetString().ShouldBe("card.data_rejected");
            seen.Add(body);
        }

        var accepted = await client.SendAsync(Post($"/accounts/{account}/card-purchases", new CardPurchaseRequest(25m, "Padaria Central", "pedido-0001")));
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK);
        seen.Add(await accepted.Content.ReadAsStringAsync());
        seen.Add(await client.GetStringAsync($"/accounts/{account}/ledger"));
        seen.Add(await Eventually.AsyncValue(() => StatementWithAsync(client, account, "Padaria Central"), TimeSpan.FromSeconds(60)));
        return (account, seen);
    }

    private static async Task<string?> StatementWithAsync(HttpClient client, Guid account, string merchant)
    {
        using var response = await client.GetAsync($"/accounts/{account}/statement");
        var body = await response.Content.ReadAsStringAsync();
        return response.IsSuccessStatusCode && body.Contains(merchant, StringComparison.Ordinal) ? body : null;
    }

    private static async Task<List<string>> EventsOfAsync(IServiceProvider services, Guid account)
    {
        var events = await services.GetRequiredService<IEventStore>().ReadStreamAsync(StreamId.For("account", account), 0, default);
        events.Count.ShouldBe(3);
        return [.. events.Select(e => JsonSerializer.Serialize(e.Data, e.Data.GetType()) + JsonSerializer.Serialize(e.Metadata))];
    }

    private static void ShouldCarryNoCardData(IReadOnlyCollection<string> everything)
    {
        everything.ShouldContain(text => text.Contains("Padaria Central", StringComparison.Ordinal));
        var leaks = everything.Where(text => CardData.Contains(text) || text.Contains(Pan, StringComparison.Ordinal) || text.Contains("5555555555554444", StringComparison.Ordinal))
            .Select(text => text.Length > 120 ? text[..120] : text).ToList();
        leaks.ShouldBeEmpty();
    }

    [Fact]
    public async Task Card_data_sent_to_the_card_purchase_is_rejected_and_appears_in_no_response_log_span_or_event()
    {
        var logs = new CapturingLogs();
        using var spans = new CapturingSpans();
        await using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureLogging(l => l.AddProvider(logs)));
        using var client = host.CreateClient();

        var (account, seen) = await RunCardFlowAsync(client);
        var events = await EventsOfAsync(host.Services, account);

        logs.Lines.ShouldNotBeEmpty();
        spans.Lines.ShouldContain(line => line.Contains("command=card-purchase", StringComparison.Ordinal));
        ShouldCarryNoCardData([.. seen, .. events, .. logs.Lines, .. spans.Lines]);
    }

    [RequiresInfraFact(2113, 27017, 9092)]
    public async Task Against_the_real_stores_no_card_data_reaches_eventstoredb_mongo_or_kafka()
    {
        var database = "lab_test_" + Guid.NewGuid().ToString("N")[..12];
        var topic = "lab.test." + Guid.NewGuid().ToString("N")[..10];
        await Lab.Kafka.KafkaTopics.EnsureAsync(RequiresInfraFactAttribute.KafkaBootstrap, topic);
        var logs = new CapturingLogs();
        using var spans = new CapturingSpans();
        try
        {
            await using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
                .UseSetting("Kafka:BootstrapServers", RequiresInfraFactAttribute.KafkaBootstrap)
                .UseSetting("Kafka:Topic", topic)
                .UseSetting("EventStore:Provider", "EventStoreDb")
                .UseSetting("EventStore:ConnectionString", RequiresInfraFactAttribute.EventStoreConnection)
                .UseSetting("Mongo:ConnectionString", RequiresInfraFactAttribute.MongoConnection)
                .UseSetting("Mongo:Database", database)
                .ConfigureLogging(l => l.AddProvider(logs)));
            using var client = host.CreateClient();

            var (account, seen) = await RunCardFlowAsync(client);
            var events = await EventsOfAsync(host.Services, account);
            var raw = await RawStreamAsync(account);
            var kafka = ReadTopic(topic, account, expected: 3);
            var mongo = await DumpMongoAsync(database);

            raw.Count.ShouldBe(3);
            kafka.Count.ShouldBe(3);
            kafka.ShouldContain(message => message.Contains(AccountEventTypes.CardPurchaseAuthorized, StringComparison.Ordinal));
            mongo.ShouldNotBeEmpty();
            ShouldCarryNoCardData([.. seen, .. events, .. raw, .. kafka, .. mongo, .. logs.Lines, .. spans.Lines]);
        }
        finally
        {
            await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(database);
            await Lab.Kafka.KafkaTopics.DeleteAsync(RequiresInfraFactAttribute.KafkaBootstrap, topic);
        }
    }

    private static async Task<List<string>> RawStreamAsync(Guid account)
    {
        await using var client = new EventStoreClient(EventStoreClientSettings.Create(RequiresInfraFactAttribute.EventStoreConnection));
        var found = new List<string>();
        await foreach (var resolved in client.ReadStreamAsync(Direction.Forwards, $"account-{account}", StreamPosition.Start))
        {
            found.Add($"{resolved.Event.EventType} {Encoding.UTF8.GetString(resolved.Event.Data.Span)} {Encoding.UTF8.GetString(resolved.Event.Metadata.Span)}");
        }

        return found;
    }

    private static async Task<List<string>> DumpMongoAsync(string database)
    {
        var db = new MongoClient(RequiresInfraFactAttribute.MongoConnection).GetDatabase(database);
        var found = new List<string>();
        foreach (var name in await (await db.ListCollectionNamesAsync()).ToListAsync())
        {
            var documents = await db.GetCollection<BsonDocument>(name).Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
            found.AddRange(documents.Select(d => $"{name} {d.ToJson()}"));
        }

        return found;
    }

    private static List<string> ReadTopic(string topic, Guid account, int expected)
    {
        using var consumer = new Confluent.Kafka.ConsumerBuilder<string?, string>(new Confluent.Kafka.ConsumerConfig
        {
            BootstrapServers = RequiresInfraFactAttribute.KafkaBootstrap,
            GroupId = "pci-" + Guid.NewGuid().ToString("N")[..8],
            AutoOffsetReset = Confluent.Kafka.AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
        }).Build();
        consumer.Subscribe(topic);

        var found = new Dictionary<string, string>();
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (found.Count < expected && DateTime.UtcNow < deadline)
        {
            var result = consumer.Consume(TimeSpan.FromMilliseconds(500));
            if (result?.Message.Key == account.ToString())
            {
                var headers = string.Join(' ', result.Message.Headers.Select(h => $"{h.Key}={Encoding.UTF8.GetString(h.GetValueBytes())}"));
                found[JsonDocument.Parse(result.Message.Value).RootElement.GetProperty("eventId").GetString()!] = $"{result.Message.Value} {headers}";
            }
        }

        return [.. found.Values];
    }
}
