using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Accounts.Contracts;
using Lab.Auth;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lab.Accounts.IntegrationTests;

public sealed class TenantIsolationTests : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly AuthSettings Settings = new(new string('s', 48));

    private readonly WebApplicationFactory<Program> _factory;

    public TenantIsolationTests(WebApplicationFactory<Program> factory) =>
        _factory = factory.WithWebHostBuilder(b => b.UseSetting("Auth:SigningKey", Settings.SigningKey));

    private static string Token(string subject, string role, string? tenant) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, TimeSpan.FromMinutes(5), tenant).Value;

    private static HttpRequestMessage Request(HttpMethod method, string url, string token, object? body = null, bool idempotent = false)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (idempotent)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        }

        return request;
    }

    private static async Task<(Guid Holder, Guid Account, string Token)> OpenAsync(HttpClient client, string tenant, string currency)
    {
        var holder = Guid.NewGuid();
        var token = Token(holder.ToString(), LabRoles.Customer, tenant);
        var response = await client.SendAsync(Request(HttpMethod.Post, "/accounts", token, new OpenAccountRequest(holder, currency), idempotent: true));
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var account = (await response.Content.ReadFromJsonAsync<AccountResponse>())!;
        account.TenantId.ShouldBe(tenant);
        return (holder, account.AccountId, token);
    }

    private static async Task<string> ProblemTitleAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("title").GetString()!;

    [Fact]
    public async Task A_bank_opens_accounts_only_in_its_own_currency()
    {
        using var client = _factory.CreateClient();
        var holder = Guid.NewGuid();

        var wrong = await client.SendAsync(Request(HttpMethod.Post, "/accounts", Token(holder.ToString(), LabRoles.Customer, "uk"), new OpenAccountRequest(holder, "BRL"), idempotent: true));

        wrong.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await ProblemTitleAsync(wrong)).ShouldBe("account.currency_not_allowed");
        await OpenAsync(client, "uk", "GBP");
        await OpenAsync(client, "us", "USD");
    }

    [Fact]
    public async Task A_token_with_no_known_tenant_cannot_open_an_account()
    {
        using var client = _factory.CreateClient();
        var holder = Guid.NewGuid();

        foreach (var tenant in new string?[] { null, "mars" })
        {
            var response = await client.SendAsync(Request(HttpMethod.Post, "/accounts", Token(holder.ToString(), LabRoles.Customer, tenant), new OpenAccountRequest(holder, "BRL"), idempotent: true));

            response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await ProblemTitleAsync(response)).ShouldBe("tenant.unknown");
        }
    }

    [Fact]
    public async Task Another_tenants_account_answers_exactly_like_one_that_does_not_exist()
    {
        using var client = _factory.CreateClient();
        var (_, ukAccount, _) = await OpenAsync(client, "uk", "GBP");
        var (_, _, usToken) = await OpenAsync(client, "us", "USD");

        var other = await client.SendAsync(Request(HttpMethod.Get, $"/accounts/{ukAccount}/ledger", usToken));
        var missing = await client.SendAsync(Request(HttpMethod.Get, $"/accounts/{Guid.NewGuid()}/ledger", usToken));

        other.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ProblemTitleAsync(other)).ShouldBe(await ProblemTitleAsync(missing));
    }

    [Fact]
    public async Task A_customer_of_another_tenant_can_neither_read_nor_write_and_the_money_does_not_move()
    {
        using var client = _factory.CreateClient();
        var (_, ukAccount, ukToken) = await OpenAsync(client, "uk", "GBP");
        await client.SendAsync(Request(HttpMethod.Post, $"/accounts/{ukAccount}/deposits", ukToken, new MoneyRequest(100m), idempotent: true));
        var (_, _, usToken) = await OpenAsync(client, "us", "USD");

        foreach (var attempt in new[]
        {
            Request(HttpMethod.Get, $"/accounts/{ukAccount}/ledger", usToken),
            Request(HttpMethod.Get, $"/accounts/{ukAccount}/statement", usToken),
            Request(HttpMethod.Post, $"/accounts/{ukAccount}/deposits", usToken, new MoneyRequest(50m), idempotent: true),
            Request(HttpMethod.Post, $"/accounts/{ukAccount}/withdrawals", usToken, new MoneyRequest(50m), idempotent: true),
        })
        {
            (await client.SendAsync(attempt)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        var ledger = await client.SendAsync(Request(HttpMethod.Get, $"/accounts/{ukAccount}/ledger", ukToken));
        (await ledger.Content.ReadFromJsonAsync<AccountResponse>())!.Balance.ShouldBe(100m);
    }

    [Fact]
    public async Task A_service_token_bound_to_one_tenant_never_reaches_another_but_a_platform_token_does()
    {
        using var client = _factory.CreateClient();
        var (_, ukAccount, _) = await OpenAsync(client, "uk", "GBP");

        (await client.SendAsync(Request(HttpMethod.Post, $"/accounts/{ukAccount}/deposits", Token("transfers", LabRoles.Service, "uk"), new MoneyRequest(10m), idempotent: true)))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.SendAsync(Request(HttpMethod.Post, $"/accounts/{ukAccount}/deposits", Token("transfers", LabRoles.Service, "us"), new MoneyRequest(10m), idempotent: true)))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.SendAsync(Request(HttpMethod.Get, $"/accounts/{ukAccount}/ledger", Token("tools", LabRoles.Service, null))))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Staff_see_the_accounts_of_their_own_tenant_and_nothing_of_another()
    {
        using var client = _factory.CreateClient();
        var (_, ukAccount, _) = await OpenAsync(client, "uk", "GBP");

        (await client.SendAsync(Request(HttpMethod.Get, $"/accounts/{ukAccount}/ledger", Token("ops-uk", LabRoles.Operator, "uk"))))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.SendAsync(Request(HttpMethod.Get, $"/accounts/{ukAccount}/ledger", Token("ops-us", LabRoles.Operator, "us"))))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
