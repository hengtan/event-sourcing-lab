using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Auth;
using Lab.Ledger.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lab.Ledger.IntegrationTests;

/// <summary>
/// The Ledger honors the tenant catalog: a token of an unknown or disabled tenant is refused on every route, a journal is only booked in a
/// currency the tenant allows, and no tenant reads another tenant's journals, balances, deposits, card payments or payouts.
/// </summary>
public sealed class LedgerTenantCatalogTests : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly AuthSettings Settings = new(new string('c', 48));

    private readonly WebApplicationFactory<Program> _factory;

    public LedgerTenantCatalogTests(WebApplicationFactory<Program> factory) =>
        _factory = factory.WithWebHostBuilder(b => b
            .UseSetting("Auth:SigningKey", Settings.SigningKey)
            .UseSetting("Tenants:uk:Settings:Name", "Harbour Bank UK")
            .UseSetting("Tenants:uk:Settings:Currency", "GBP")
            .UseSetting("Tenants:uk:Settings:AllowedCurrencies:0", "GBP")
            .UseSetting("Tenants:us:Settings:Name", "Liberty Trust US")
            .UseSetting("Tenants:us:Settings:Currency", "USD")
            .UseSetting("Tenants:us:Settings:AllowedCurrencies:0", "USD")
            .UseSetting("Tenants:off:Settings:Name", "Closed Bank")
            .UseSetting("Tenants:off:Settings:Currency", "GBP")
            .UseSetting("Tenants:off:Settings:Disabled", "true"));

    private static string Token(string subject, string role, string tenant) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, TimeSpan.FromMinutes(5), tenant).Value;

    private static HttpRequestMessage Req(HttpMethod method, string url, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    private static async Task<string?> Code(HttpResponseMessage response)
    {
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("title").GetString();
    }

    private static async Task ShouldRefuse(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        response.StatusCode.ShouldBe(status);
        (await Code(response)).ShouldBe(code);
    }

    private static Task<HttpResponseMessage> Fund(HttpClient client, string tenant, Guid customer, string currency, long amount) =>
        client.SendAsync(Req(HttpMethod.Post, "/wallets/fund", Token("bank", LabRoles.Service, tenant), new FundWalletRequest(customer, currency, amount)));

    public static TheoryData<string, string> RefusedTenants => new() { { "mars", "tenant.unknown" }, { "off", "tenant.disabled" } };

    [Theory]
    [MemberData(nameof(RefusedTenants))]
    public async Task Every_write_of_an_unknown_or_disabled_tenant_is_refused_before_anything_is_booked(string tenant, string code)
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        var mine = Token(customer.ToString(), LabRoles.Customer, tenant);

        await ShouldRefuse(await Fund(client, tenant, customer, "GBP", 100_00), HttpStatusCode.Forbidden, code);
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Post, "/deposits", mine, new OpenDepositRequest(customer, "GBP", 10_00, 30, 100, "acme"))), HttpStatusCode.Forbidden, code);
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Post, "/card-payments", mine, new AuthorizeCardRequest(customer, "GBP", 10_00, "shop"))), HttpStatusCode.Forbidden, code);
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Post, "/payouts", mine, new RequestPayoutRequest(customer, "GBP", 10_00, "GB29NWBK60161331926819"))), HttpStatusCode.Forbidden, code);
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Post, $"/deposits/{Guid.NewGuid()}/advance", mine)), HttpStatusCode.Forbidden, code);
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Post, "/ops/reconciliations", Token("ops", LabRoles.Operator, tenant), new RunReconciliationRequest("GBP"))), HttpStatusCode.Forbidden, code);
    }

    [Theory]
    [MemberData(nameof(RefusedTenants))]
    public async Task Every_read_of_an_unknown_or_disabled_tenant_is_refused(string tenant, string code)
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        var mine = Token(customer.ToString(), LabRoles.Customer, tenant);
        var ops = Token("ops", LabRoles.Operator, tenant);

        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Get, $"/wallets/{customer}/GBP", mine)), HttpStatusCode.Forbidden, code);
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Get, $"/wallets/{customer}/GBP/statement", mine)), HttpStatusCode.Forbidden, code);
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Get, $"/deposits/{Guid.NewGuid()}", mine)), HttpStatusCode.Forbidden, code);
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Get, $"/card-payments/{Guid.NewGuid()}", mine)), HttpStatusCode.Forbidden, code);
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Get, $"/payouts/{Guid.NewGuid()}", mine)), HttpStatusCode.Forbidden, code);
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Get, "/ledger/trial-balance", ops)), HttpStatusCode.Forbidden, code);
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Get, "/ops/summary", ops)), HttpStatusCode.Forbidden, code);
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Get, "/ops/items", ops)), HttpStatusCode.Forbidden, code);
    }

    [Fact]
    public async Task A_journal_in_a_currency_the_tenant_does_not_allow_is_refused_and_moves_nothing()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        var mine = Token(customer.ToString(), LabRoles.Customer, "uk");

        await ShouldRefuse(await Fund(client, "uk", customer, "USD", 100_00), HttpStatusCode.UnprocessableEntity, "tenant.currency_not_allowed");
        (await Fund(client, "uk", customer, "GBP", 100_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Post, "/deposits", mine, new OpenDepositRequest(customer, "USD", 10_00, 30, 100, "acme"))),
            HttpStatusCode.UnprocessableEntity, "tenant.currency_not_allowed");
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Post, "/card-payments", mine, new AuthorizeCardRequest(customer, "USD", 10_00, "shop"))),
            HttpStatusCode.UnprocessableEntity, "tenant.currency_not_allowed");
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Post, "/payouts", mine, new RequestPayoutRequest(customer, "USD", 10_00, "GB29NWBK60161331926819"))),
            HttpStatusCode.UnprocessableEntity, "tenant.currency_not_allowed");

        var usd = (await (await client.SendAsync(Req(HttpMethod.Get, $"/wallets/{customer}/USD", mine))).Content.ReadFromJsonAsync<WalletResponse>())!;
        var gbp = (await (await client.SendAsync(Req(HttpMethod.Get, $"/wallets/{customer}/GBP", mine))).Content.ReadFromJsonAsync<WalletResponse>())!;
        usd.BalanceMinor.ShouldBe(0);
        gbp.BalanceMinor.ShouldBe(100_00);
        var trial = await client.SendAsync(Req(HttpMethod.Get, "/ledger/trial-balance", Token("ops", LabRoles.Operator, "uk")));
        (await trial.Content.ReadFromJsonAsync<TrialBalanceResponse>())!.Balanced.ShouldBeTrue();
    }

    [Fact]
    public async Task A_known_tenant_runs_as_before_in_its_own_currency()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        var mine = Token(customer.ToString(), LabRoles.Customer, "us");

        (await Fund(client, "us", customer, "USD", 500_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
        var open = await client.SendAsync(Req(HttpMethod.Post, "/deposits", mine, new OpenDepositRequest(customer, "USD", 200_00, 30, 250, "acme")));
        open.StatusCode.ShouldBe(HttpStatusCode.Created);
        var card = await client.SendAsync(Req(HttpMethod.Post, "/card-payments", mine, new AuthorizeCardRequest(customer, "USD", 50_00, "shop")));
        card.StatusCode.ShouldBe(HttpStatusCode.Created);

        var wallet = (await (await client.SendAsync(Req(HttpMethod.Get, $"/wallets/{customer}/USD", mine))).Content.ReadFromJsonAsync<WalletResponse>())!;
        wallet.BalanceMinor.ShouldBe(500_00 - 200_00 + 5_00 - 50_00);
    }

    [Fact]
    public async Task One_tenant_never_reads_another_tenants_journals_balances_deposits_or_card_payments()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        var uk = Token(customer.ToString(), LabRoles.Customer, "uk");
        var us = Token(customer.ToString(), LabRoles.Customer, "us");
        (await Fund(client, "uk", customer, "GBP", 1_000_00)).StatusCode.ShouldBe(HttpStatusCode.Created);
        var deposit = (await (await client.SendAsync(Req(HttpMethod.Post, "/deposits", uk, new OpenDepositRequest(customer, "GBP", 300_00, 30, 100, "acme"))))
            .Content.ReadFromJsonAsync<DepositResponse>())!;
        var card = (await (await client.SendAsync(Req(HttpMethod.Post, "/card-payments", uk, new AuthorizeCardRequest(customer, "GBP", 40_00, "shop"))))
            .Content.ReadFromJsonAsync<CardPaymentResponse>())!;

        var wallet = (await (await client.SendAsync(Req(HttpMethod.Get, $"/wallets/{customer}/GBP", us))).Content.ReadFromJsonAsync<WalletResponse>())!;
        var statement = (await (await client.SendAsync(Req(HttpMethod.Get, $"/wallets/{customer}/GBP/statement", us))).Content.ReadFromJsonAsync<JournalsResponse>())!;
        wallet.BalanceMinor.ShouldBe(0);
        wallet.DepositedMinor.ShouldBe(0);
        statement.Journals.ShouldBeEmpty();

        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Get, $"/deposits/{deposit.DepositId}", us)), HttpStatusCode.NotFound, "aggregate.not_found");
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Post, $"/deposits/{deposit.DepositId}/redeem", us)), HttpStatusCode.NotFound, "aggregate.not_found");
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Get, $"/card-payments/{card.PaymentId}", us)), HttpStatusCode.NotFound, "aggregate.not_found");
        await ShouldRefuse(await client.SendAsync(Req(HttpMethod.Post, $"/card-payments/{card.PaymentId}/reverse", us)), HttpStatusCode.NotFound, "aggregate.not_found");

        var usTrial = (await (await client.SendAsync(Req(HttpMethod.Get, "/ledger/trial-balance", Token("ops", LabRoles.Operator, "us"))))
            .Content.ReadFromJsonAsync<TrialBalanceResponse>())!;
        usTrial.TenantId.ShouldBe("us");
        usTrial.Balances.Keys.ShouldAllBe(account => account.StartsWith("us:"));

        (await client.SendAsync(Req(HttpMethod.Get, $"/deposits/{deposit.DepositId}", uk))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.SendAsync(Req(HttpMethod.Get, $"/card-payments/{card.PaymentId}", uk))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}
