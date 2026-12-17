using System.Net;
using System.Net.Http.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Lab.Antifraud.Host;
using Lab.Checkout.Contracts;
using Lab.Inventory.Host;
using Lab.Messaging;
using Lab.Invoices.Host;
using Lab.Notifications.Host;
using Lab.Orders.Host;
using Lab.Postgres;
using Lab.Payments.Host;
using Lab.TestSupport;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Lab.Checkout.IntegrationTests;

/// <summary>
/// Starts the real services in one process, each with its own database and topics, against real Postgres and Kafka.
/// Every run gets a unique suffix, so runs never see each other's data.
/// </summary>
internal sealed class CheckoutHarness : IAsyncDisposable
{
    private static readonly string[] Services = ["orders", "inventory", "payments", "invoices", "notifications", "antifraud"];

    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];

    private readonly string _masterKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    private readonly List<WebApplication> _apps = [];
    private readonly decimal _paymentLimit;
    private readonly IReadOnlyDictionary<string, string?> _extraConfig;

    private CheckoutHarness(decimal paymentLimit, IReadOnlyDictionary<string, string?>? extraConfig)
    {
        _paymentLimit = paymentLimit;
        _extraConfig = extraConfig ?? new Dictionary<string, string?>();
    }

    public HttpClient Orders { get; private set; } = null!;

    public HttpClient Inventory { get; private set; } = null!;

    public HttpClient Payments { get; private set; } = null!;

    public HttpClient Invoices { get; private set; } = null!;

    public HttpClient Notifications { get; private set; } = null!;

    public HttpClient? Antifraud { get; private set; }

    /// <summary>The prefix of every topic and consumer group of this run.</summary>
    public string Prefix => $"t{_suffix}.";

    public static IReadOnlyList<string> ServiceNames => Services;

    public static async Task<CheckoutHarness> StartAsync(
        Action<IServiceCollection>? invoiceServices = null, bool antifraud = true, decimal paymentLimit = 10_000m,
        Action<IServiceCollection>? paymentServices = null, IReadOnlyDictionary<string, string?>? extraConfig = null)
    {
        var harness = new CheckoutHarness(paymentLimit, extraConfig);
        harness.Orders = await harness.StartServiceAsync("orders", OrdersService.Build);
        harness.Inventory = await harness.StartServiceAsync("inventory", InventoryService.Build);
        harness.Payments = await harness.StartServiceAsync("payments", PaymentsService.Build, paymentServices);
        harness.Invoices = await harness.StartServiceAsync("invoices", InvoicesService.Build, invoiceServices);
        harness.Notifications = await harness.StartServiceAsync("notifications", NotificationsService.Build);
        if (antifraud)
        {
            await harness.StartAntifraudAsync();
        }

        return harness;
    }

    public async Task StartAntifraudAsync() => Antifraud = await StartServiceAsync("antifraud", AntifraudService.Build);

    public async Task SeedStockAsync(string sku, int available) =>
        (await Inventory.PutAsJsonAsync($"/stock/{sku}", new SetStockRequest(available))).EnsureSuccessStatusCode();

    public async Task<Guid> PlaceOrderAsync(
        string sku, int quantity, decimal unitPrice, Guid? orderId = null, Guid? customerId = null, string email = "ana@example.com",
        string? correlationId = null)
    {
        var id = orderId ?? Guid.NewGuid();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/orders")
        {
            Content = JsonContent.Create(new PlaceOrderRequest(customerId ?? Guid.NewGuid(), email, [new OrderLine(sku, quantity, unitPrice)])),
        };
        request.Headers.Add("Idempotency-Key", id.ToString());
        if (correlationId is not null)
        {
            request.Headers.Add("X-Correlation-Id", correlationId);
        }

        var response = await Orders.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        if (correlationId is not null)
        {
            response.Headers.GetValues("X-Correlation-Id").Single().ShouldBe(correlationId);
        }

        return id;
    }

    public static async Task<T?> GetOrNullAsync<T>(HttpClient client, string url) where T : class
    {
        var response = await client.GetAsync(url);
        return response.StatusCode == HttpStatusCode.NotFound ? null : await response.Content.ReadFromJsonAsync<T>();
    }

    public Task<OrderResponse> OrderInAsync(Guid id, string status) =>
        Eventually.AsyncValue(async () => await GetOrNullAsync<OrderResponse>(Orders, $"/orders/{id}") is { } o && o.Status == status ? o : null,
            TimeSpan.FromSeconds(45));

    /// <summary>Everything a service keeps at rest for one query, flattened to text so a test can search it.</summary>
    public async Task<string> StoredTextAsync(string service, string sql)
    {
        await using var source = NpgsqlDataSource.Create(PostgresDatabase.WithDatabase(PgSchema.Admin, $"{service}_{_suffix}"));
        await using var command = source.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        var text = new System.Text.StringBuilder();
        while (await reader.ReadAsync())
        {
            for (var i = 0; i < reader.FieldCount; i++)
            {
                text.Append(reader.GetValue(i)).Append('|');
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// Reads a topic from the beginning, the way a new consumer or a replay would. A new consumer needs time to join its group on a cold broker,
    /// so it waits for the first message before it treats silence as the end of the topic.
    /// </summary>
    public List<string> ReadTopic(string topic) => LabBroker.IsServiceBus ? ReadServiceBusLog(Prefix + topic) : ReadKafkaTopic(topic);

    private static List<string> ReadServiceBusLog(string topic)
    {
        using var http = new HttpClient { BaseAddress = new Uri(LabBroker.ServiceBusUrl) };
        List<string> Read() =>
            http.GetFromJsonAsync<List<System.Text.Json.Nodes.JsonObject>>($"/topics/{Uri.EscapeDataString(topic)}/log").GetAwaiter().GetResult()!
                .Select(m => m["payload"]!.GetValue<string>()).ToList();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        var values = Read();
        while (values.Count == 0 && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(500);
            values = Read();
        }

        Thread.Sleep(2000);
        return Read();
    }

    private List<string> ReadKafkaTopic(string topic)
    {
        using var consumer = new ConsumerBuilder<string?, string>(new ConsumerConfig
        {
            BootstrapServers = RequiresInfraFactAttribute.KafkaBootstrap,
            GroupId = "reader-" + Guid.NewGuid().ToString("N")[..8],
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
            AllowAutoCreateTopics = false,
        }).Build();
        consumer.Subscribe(Prefix + topic);
        var values = new List<string>();
        var firstMessageDeadline = DateTime.UtcNow.AddSeconds(30);
        while (values.Count == 0 && DateTime.UtcNow < firstMessageDeadline)
        {
            if (consumer.Consume(TimeSpan.FromSeconds(2)) is { } first)
            {
                values.Add(first.Message.Value);
            }
        }

        while (consumer.Consume(TimeSpan.FromSeconds(4)) is { } result)
        {
            values.Add(result.Message.Value);
        }

        return values;
    }

    /// <summary>The outbox backlog of one service, read from its own database the way its relay reports it.</summary>
    public async Task<OutboxBacklog> OutboxBacklogAsync(string service)
    {
        await using var source = NpgsqlDataSource.Create(PostgresDatabase.WithDatabase(PgSchema.Admin, $"{service}_{_suffix}"));
        return await new PostgresOutboxStore(source, TimeProvider.System).GetBacklogAsync(default);
    }

    public async Task<long> CountAsync(string service, string sql)
    {
        await using var source = NpgsqlDataSource.Create(PostgresDatabase.WithDatabase(PgSchema.Admin, $"{service}_{_suffix}"));
        await using var command = source.CreateCommand(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The configuration a second instance of a service needs to join this run, as command line arguments.</summary>
    public IReadOnlyList<string> ArgumentsFor(string service) =>
        [.. Configuration(service).Select(c => $"--{c.Key}={c.Value}")];

    public async Task<int> StockAsync(string sku) => (await GetOrNullAsync<StockResponse>(Inventory, $"/stock/{sku}"))!.Available;

    private async Task<HttpClient> StartServiceAsync(
        string service, Func<string[], HostOverrides?, WebApplication> build, Action<IServiceCollection>? services = null)
    {
        var app = build([], new HostOverrides(
            Config: Configuration(service),
            WebHost: host => host.UseTestServer(),
            Services: services));
        await app.StartAsync();
        _apps.Add(app);
        return app.GetTestClient();
    }

    private Dictionary<string, string?> Configuration(string service)
    {
        var config = new Dictionary<string, string?>
        {
            ["Postgres:Database"] = $"{service}_{_suffix}",
            ["Kafka:TopicPrefix"] = Prefix,
            ["Privacy:Database"] = $"privacy_{_suffix}",
            ["Privacy:MasterKey"] = _masterKey,
            ["Payments:Limit"] = _paymentLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [Lab.Auth.AuthExtensions.OpenWhenUnconfiguredSetting] = "true",
        };
        if (LabBroker.IsServiceBus)
        {
            config["Broker:Provider"] = "ServiceBusSimulated";
            config["Broker:ServiceBus:BaseUrl"] = LabBroker.ServiceBusUrl;
        }

        foreach (var (key, value) in _extraConfig)
        {
            config[key] = value;
        }

        return config;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var app in _apps)
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }
        finally
        {
            await CleanUpAsync();
        }
    }

    private async Task CleanUpAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using (var admin = NpgsqlDataSource.Create(PgSchema.Admin))
        {
            await using (var dropPrivacy = admin.CreateCommand($"DROP DATABASE IF EXISTS \"privacy_{_suffix}\" WITH (FORCE)"))
            {
                await dropPrivacy.ExecuteNonQueryAsync();
            }

            foreach (var service in Services)
            {
                await using var drop = admin.CreateCommand($"DROP DATABASE IF EXISTS \"{service}_{_suffix}\" WITH (FORCE)");
                await drop.ExecuteNonQueryAsync();
            }
        }

        if (LabBroker.IsServiceBus)
        {
            using var http = new HttpClient { BaseAddress = new Uri(LabBroker.ServiceBusUrl) };
            (await http.DeleteAsync($"/topics?prefix={Uri.EscapeDataString(Prefix)}")).EnsureSuccessStatusCode();
            return;
        }

        await Lab.Kafka.KafkaTopics.DeleteByPrefixAsync(RequiresInfraFactAttribute.KafkaBootstrap, Prefix);
    }
}

internal static class PgSchema
{
    public const string Admin = "Host=localhost;Port=5432;Username=lab;Password=lab;Database=ledger";
}
