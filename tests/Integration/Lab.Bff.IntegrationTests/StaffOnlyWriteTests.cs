using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Auth;
using Lab.Identity.Host;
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
/// through. The Inventory runs without its Kafka consumers, which this decision never reaches.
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

    private static Task<(WebApplication App, string Url)> StartInventoryAsync() =>
        StartAsync(InventoryService.Build([], new HostOverrides(
            Config: new Dictionary<string, string?>
            {
                ["Auth:SigningKey"] = SigningKey,
                ["RateLimit:Global:Permit"] = "100000",
                ["RateLimit:Write:Permit"] = "100000",
            },
            WebHost: b => b.UseUrls("http://127.0.0.1:0"),
            Services: s => s.RemoveAll<IHostedService>())));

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
        var (inventory, inventoryUrl) = await StartInventoryAsync();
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
        unused.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Straight_to_the_inventory_no_token_is_401_and_a_customer_token_is_403()
    {
        var (inventory, inventoryUrl) = await StartInventoryAsync();
        await using var _ = inventory;
        using var http = new HttpClient { BaseAddress = new Uri(inventoryUrl) };
        var issuer = new TokenIssuer(new AuthSettings(SigningKey), TimeProvider.System);

        (await http.PutAsJsonAsync("/stock/x", new { available = 5 })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await http.GetAsync("/stock/x")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var asCustomer = new HttpRequestMessage(HttpMethod.Put, "/stock/x") { Content = JsonContent.Create(new { available = 5 }) };
        asCustomer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuer.Issue(Guid.NewGuid().ToString(), LabRoles.Customer, TimeSpan.FromMinutes(5), "default").Value);
        (await http.SendAsync(asCustomer)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await http.GetAsync("/health")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}
