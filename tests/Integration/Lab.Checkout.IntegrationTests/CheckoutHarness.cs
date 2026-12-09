using System.Net;
using System.Net.Http.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Lab.Antifraud.Host;
using Lab.Checkout.Contracts;
using Lab.Inventory.Host;
using Lab.Invoices.Host;
using Lab.Notifications.Host;
using Lab.Orders.Host;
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
    private readonly List<WebApplication> _apps = [];
    private readonly decimal _paymentLimit;

    private CheckoutHarness(decimal paymentLimit) => _paymentLimit = paymentLimit;

    public HttpClient Orders { get; private set; } = null!;

    public HttpClient Inventory { get; private set; } = null!;

    public HttpClient Payments { get; private set; } = null!;

    public HttpClient Invoices { get; private set; } = null!;

    public HttpClient Notifications { get; private set; } = null!;

    public HttpClient? Antifraud { get; private set; }

    private string Prefix => $"t{_suffix}.";

    public static async Task<CheckoutHarness> StartAsync(
        Action<IServiceCollection>? invoiceServices = null, bool antifraud = true, decimal paymentLimit = 10_000m)
    {
        var harness = new CheckoutHarness(paymentLimit);
        harness.Orders = await harness.StartServiceAsync("orders", OrdersService.Build);
        harness.Inventory = await harness.StartServiceAsync("inventory", InventoryService.Build);
        harness.Payments = await harness.StartServiceAsync("payments", PaymentsService.Build);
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

    public async Task<Guid> PlaceOrderAsync(string sku, int quantity, decimal unitPrice, Guid? orderId = null)
    {
        var id = orderId ?? Guid.NewGuid();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/orders")
        {
            Content = JsonContent.Create(new PlaceOrderRequest(Guid.NewGuid(), "ana@example.com", [new OrderLine(sku, quantity, unitPrice)])),
        };
        request.Headers.Add("Idempotency-Key", id.ToString());
        var response = await Orders.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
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

    public async Task<int> StockAsync(string sku) => (await GetOrNullAsync<StockResponse>(Inventory, $"/stock/{sku}"))!.Available;

    private async Task<HttpClient> StartServiceAsync(
        string service, Func<string[], HostOverrides?, WebApplication> build, Action<IServiceCollection>? services = null)
    {
        var app = build([], new HostOverrides(
            Config: new Dictionary<string, string?>
            {
                ["Postgres:Database"] = $"{service}_{_suffix}",
                ["Kafka:TopicPrefix"] = Prefix,
                ["Payments:Limit"] = _paymentLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
            WebHost: host => host.UseTestServer(),
            Services: services));
        await app.StartAsync();
        _apps.Add(app);
        return app.GetTestClient();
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
            foreach (var service in Services)
            {
                await using var drop = admin.CreateCommand($"DROP DATABASE IF EXISTS \"{service}_{_suffix}\" WITH (FORCE)");
                await drop.ExecuteNonQueryAsync();
            }
        }

        using var kafka = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = RequiresInfraFactAttribute.KafkaBootstrap }).Build();
        var topics = kafka.GetMetadata(TimeSpan.FromSeconds(5)).Topics.Select(t => t.Topic).Where(t => t.StartsWith(Prefix, StringComparison.Ordinal)).ToList();
        if (topics.Count > 0)
        {
            await kafka.DeleteTopicsAsync(topics);
        }
    }
}

internal static class PgSchema
{
    public const string Admin = "Host=localhost;Port=5432;Username=lab;Password=lab;Database=ledger";
}
