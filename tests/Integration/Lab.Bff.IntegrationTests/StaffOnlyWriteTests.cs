using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Auth;
using Lab.Checkout.Contracts;
using Lab.Identity.Host;
using Lab.Inventory;
using Lab.Inventory.Host;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Lab.Bff.IntegrationTests;

/// <summary>
/// The whole path a browser takes: a real customer signs up and logs in on the real Identity, the BFF holds the token behind a cookie and
/// forwards it, and the real Inventory decides. Setting stock is a staff write, so the customer gets 403 even though the BFF lets the call
/// through. The Inventory runs without its Kafka consumers, which this decision never reaches, and over an in-memory stock, so the test can
/// see that a refused write left nothing behind. A recorder in front of the Inventory shows the 403 is the Inventory's own answer and not
/// the BFF's CSRF check, which also answers 403.
/// </summary>
public sealed class StaffOnlyWriteTests
{
    private const string SigningKey = "staff-only-write-integration-signing-key-0123456789";
    private const string Password = "a long enough password";

    private static async Task<(WebApplication App, string Url)> StartAsync(WebApplication app)
    {
        await app.StartAsync();
        return (app, app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
    }

    private static Task<(WebApplication App, string Url)> StartIdentityAsync() =>
        StartAsync(IdentityHost.Build([], new HostOverrides(
            Config: new Dictionary<string, string?>
            {
                ["Auth:SigningKey"] = SigningKey,
                ["ASPNETCORE_ENVIRONMENT"] = "Development",
                ["Email:Provider"] = "fake",
                ["Email:DevOutbox"] = "true",
                ["RateLimit:Global:Permit"] = "100000",
                ["RateLimit:Confirm:Permit"] = "100000",
                ["RateLimit:Login:Permit"] = "100000",
                ["RateLimit:Register:Permit"] = "100000",
            },
            WebHost: b => b.UseUrls("http://127.0.0.1:0"))));

    private static Task<(WebApplication App, string Url)> StartInventoryAsync(InMemoryStock stock, ConcurrentQueue<string> answered) =>
        StartAsync(InventoryService.Build([], new HostOverrides(
            Config: new Dictionary<string, string?>
            {
                ["Auth:SigningKey"] = SigningKey,
                ["RateLimit:Global:Permit"] = "100000",
                ["RateLimit:Write:Permit"] = "100000",
            },
            WebHost: b => b.UseUrls("http://127.0.0.1:0"),
            Services: s =>
            {
                s.RemoveAll<IHostedService>();
                s.RemoveAll<IStockRepository>();
                s.AddSingleton<IStockRepository>(stock);
                s.AddSingleton<IStartupFilter>(new AnswerRecorder(answered));
            })));

    private static string Token(TokenIssuer issuer, string role) => issuer.Issue(Guid.NewGuid().ToString(), role, TimeSpan.FromMinutes(5), "default").Value;

    private static Task<HttpResponseMessage> PutStockAsync(HttpClient http, string? token, int available)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, "/stock/x") { Content = JsonContent.Create(new { available }) };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return http.SendAsync(request);
    }

    private static Task<HttpResponseMessage> GetStockAsync(HttpClient http, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/stock/x");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http.SendAsync(request);
    }

    private static async Task ConfirmAsync(string identityUrl, string email)
    {
        using var direct = new HttpClient { BaseAddress = new Uri(identityUrl) };
        var messages = await direct.GetFromJsonAsync<System.Text.Json.JsonElement>($"/dev/outbox?to={Uri.EscapeDataString(email)}");
        var body = messages.EnumerateArray().Last(m => m.GetProperty("kind").GetString() == "Confirmation").GetProperty("body").GetString()!;
        var start = body.IndexOf("?token=", StringComparison.Ordinal) + "?token=".Length;
        var token = body[start..body.IndexOfAny(['\n', '\r', ' '], start)];
        (await direct.PostAsJsonAsync("/customers/confirm", new { token })).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_customer_cookie_through_the_bff_cannot_set_stock_and_gets_403_from_the_inventory()
    {
        var (identity, identityUrl) = await StartIdentityAsync();
        await using var _ = identity;
        var stock = new InMemoryStock();
        var answered = new ConcurrentQueue<string>();
        var (inventory, inventoryUrl) = await StartInventoryAsync(stock, answered);
        await using var __ = inventory;
        await using var unused = await FakeUpstream.StartAsync();
        await using var bff = await RunningBff.StartAsync(unused, new()
        {
            ["Bff:Upstreams:identity"] = identityUrl,
            ["Bff:Upstreams:inventory"] = inventoryUrl,
        });
        using var browser = bff.Browser();
        (await browser.SendAsync("POST", "/api/identity/customers", new { email = "shopper@example.com", password = Password })).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await ConfirmAsync(identityUrl, "shopper@example.com");
        (await browser.LoginAsync("shopper@example.com", Password)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await browser.SendAsync("GET", "/api/identity/me")).StatusCode.ShouldBe(HttpStatusCode.OK);

        var write = await browser.SendAsync("PUT", "/api/inventory/stock/x", new { available = 5 });

        write.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        answered.ShouldContain("PUT /stock/x 403");
        stock.Levels.ShouldBeEmpty();
        var read = await browser.SendAsync("GET", "/api/inventory/stock/x");
        read.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await read.ProblemTitleAsync()).ShouldBe("stock.not_found");
        answered.ShouldContain("GET /stock/x 404");
        unused.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Straight_to_the_inventory_no_token_is_401_a_customer_or_service_token_is_403_and_only_staff_writes()
    {
        var stock = new InMemoryStock();
        var (inventory, inventoryUrl) = await StartInventoryAsync(stock, new ConcurrentQueue<string>());
        await using var _ = inventory;
        using var http = new HttpClient { BaseAddress = new Uri(inventoryUrl) };
        var issuer = new TokenIssuer(new AuthSettings(SigningKey), TimeProvider.System);

        (await PutStockAsync(http, null, 5)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await http.GetAsync("/stock/x")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await PutStockAsync(http, Token(issuer, LabRoles.Customer), 5)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await PutStockAsync(http, Token(issuer, LabRoles.Service), 5)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        stock.Levels.ShouldBeEmpty();

        (await PutStockAsync(http, Token(issuer, LabRoles.Operator), 7)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var read = await GetStockAsync(http, Token(issuer, LabRoles.Customer));
        read.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await read.Content.ReadFromJsonAsync<StockResponse>())!.Available.ShouldBe(7);

        (await http.GetAsync("/health")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>Writes what the Inventory answered, after its whole pipeline ran, as "METHOD /path status".</summary>
    private sealed class AnswerRecorder(ConcurrentQueue<string> answered) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, pipeline) =>
            {
                await pipeline();
                answered.Enqueue($"{context.Request.Method} {context.Request.Path} {context.Response.StatusCode}");
            });
            next(app);
        };
    }

    /// <summary>The stock levels a write set, so a test can see that a refused write left nothing behind. Only the HTTP routes use it.</summary>
    private sealed class InMemoryStock : IStockRepository
    {
        private readonly ConcurrentDictionary<string, int> _levels = new(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, int> Levels => _levels;

        public Task<IReadOnlyDictionary<string, int>> LockAsync(IReadOnlyCollection<string> skus, CancellationToken ct) => throw new NotSupportedException();

        public Task ReserveAsync(Guid orderId, IReadOnlyList<OrderLine> lines, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> ReleaseAsync(Guid orderId, CancellationToken ct) => throw new NotSupportedException();

        public Task SetAsync(string sku, int available, CancellationToken ct)
        {
            _levels[sku] = available;
            return Task.CompletedTask;
        }

        public Task<int?> GetAsync(string sku, CancellationToken ct) => Task.FromResult(_levels.TryGetValue(sku, out var available) ? available : (int?)null);
    }
}
