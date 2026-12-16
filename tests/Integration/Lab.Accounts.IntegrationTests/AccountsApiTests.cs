using System.Net;
using System.Net.Http.Json;
using Lab.Accounts.Contracts;
using Lab.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lab.Accounts.IntegrationTests;

public sealed class AccountsApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public AccountsApiTests(WebApplicationFactory<Program> factory) => _factory = factory;

    private static HttpRequestMessage Post(string url, object body, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return request;
    }

    private static async Task<T?> GetOrNull<T>(HttpClient client, string url) where T : class
    {
        var response = await client.GetAsync(url);
        return response.StatusCode == HttpStatusCode.NotFound ? null : await response.Content.ReadFromJsonAsync<T>();
    }

    private static async Task<AccountResponse> OpenAsync(HttpClient client)
    {
        var response = await client.SendAsync(Post("/accounts", new OpenAccountRequest(Guid.NewGuid(), "BRL"), Guid.NewGuid().ToString()));
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<AccountResponse>())!;
    }

    [Fact]
    public async Task Full_account_lifecycle_over_http()
    {
        using var client = _factory.CreateClient();
        var account = await OpenAsync(client);

        var deposit = await client.SendAsync(Post($"/accounts/{account.AccountId}/deposits", new MoneyRequest(10_000m), Guid.NewGuid().ToString()));
        var withdraw = await client.SendAsync(Post($"/accounts/{account.AccountId}/withdrawals", new MoneyRequest(1_500m), Guid.NewGuid().ToString()));
        var ledger = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{account.AccountId}/ledger");
        var read = await Eventually.AsyncValue(async () =>
            await GetOrNull<AccountResponse>(client, $"/accounts/{account.AccountId}") is { Version: 2 } r ? r : null);

        deposit.StatusCode.ShouldBe(HttpStatusCode.OK);
        withdraw.StatusCode.ShouldBe(HttpStatusCode.OK);
        ledger!.Balance.ShouldBe(8_500m);
        read.Balance.ShouldBe(8_500m);
    }

    [Fact]
    public async Task Replaying_a_write_with_the_same_idempotency_key_has_no_second_effect()
    {
        using var client = _factory.CreateClient();
        var account = await OpenAsync(client);
        var key = Guid.NewGuid().ToString();

        var first = await client.SendAsync(Post($"/accounts/{account.AccountId}/deposits", new MoneyRequest(100m), key));
        var second = await client.SendAsync(Post($"/accounts/{account.AccountId}/deposits", new MoneyRequest(100m), key));
        var read = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{account.AccountId}/ledger");

        read!.Balance.ShouldBe(100m);
        first.Headers.Contains("Idempotency-Replayed").ShouldBeFalse();
        second.Headers.GetValues("Idempotency-Replayed").ShouldBe(["true"]);
    }

    [Fact]
    public async Task A_card_purchase_debits_the_account_and_feeds_the_monthly_spending()
    {
        using var client = _factory.CreateClient();
        var account = await OpenAsync(client);
        await client.SendAsync(Post($"/accounts/{account.AccountId}/deposits", new MoneyRequest(1_000m), Guid.NewGuid().ToString()));
        var key = Guid.NewGuid().ToString();

        var first = await client.SendAsync(Post($"/accounts/{account.AccountId}/card-purchases", new CardPurchaseRequest(250m, "Mercado Livre"), key));
        var replay = await client.SendAsync(Post($"/accounts/{account.AccountId}/card-purchases", new CardPurchaseRequest(250m, "Mercado Livre"), key));
        var ledger = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{account.AccountId}/ledger");
        var month = DateTime.UtcNow.ToString("yyyy-MM");
        var spending = await Eventually.AsyncValue(async () =>
            await client.GetFromJsonAsync<SpendingResponse>($"/accounts/{account.AccountId}/spending/{month}") is { Spent: > 0 } s ? s : null);

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        replay.StatusCode.ShouldBe(HttpStatusCode.OK);
        ledger!.Balance.ShouldBe(750m);
        spending.Spent.ShouldBe(250m);
    }

    [Fact]
    public async Task A_card_purchase_without_a_merchant_is_400_and_one_above_the_balance_is_422()
    {
        using var client = _factory.CreateClient();
        var account = await OpenAsync(client);
        await client.SendAsync(Post($"/accounts/{account.AccountId}/deposits", new MoneyRequest(100m), Guid.NewGuid().ToString()));

        var noMerchant = await client.SendAsync(Post($"/accounts/{account.AccountId}/card-purchases", new CardPurchaseRequest(10m, " "), Guid.NewGuid().ToString()));
        var tooMuch = await client.SendAsync(Post($"/accounts/{account.AccountId}/card-purchases", new CardPurchaseRequest(500m, "Loja"), Guid.NewGuid().ToString()));
        var noKey = await client.SendAsync(Post($"/accounts/{account.AccountId}/card-purchases", new CardPurchaseRequest(10m, "Loja")));

        noMerchant.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await noMerchant.Content.ReadAsStringAsync()).ShouldContain("card.merchant_required");
        tooMuch.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        noKey.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Overdraft_is_422_with_a_problem_document()
    {
        using var client = _factory.CreateClient();
        var account = await OpenAsync(client);

        var response = await client.SendAsync(Post($"/accounts/{account.AccountId}/withdrawals", new MoneyRequest(1m), Guid.NewGuid().ToString()));

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).ShouldContain("account.insufficient_funds");
    }

    [Fact]
    public async Task Writes_without_an_idempotency_key_are_rejected()
    {
        using var client = _factory.CreateClient();

        var response = await client.SendAsync(Post("/accounts", new OpenAccountRequest(Guid.NewGuid(), "BRL")));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Unknown_account_is_404()
    {
        using var client = _factory.CreateClient();

        (await client.GetAsync($"/accounts/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync($"/accounts/{Guid.NewGuid()}/ledger")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Reusing_an_idempotency_key_with_another_payload_is_422()
    {
        using var client = _factory.CreateClient();
        var account = await OpenAsync(client);
        var key = Guid.NewGuid().ToString();

        (await client.SendAsync(Post($"/accounts/{account.AccountId}/deposits", new MoneyRequest(10m), key))).EnsureSuccessStatusCode();
        var reuse = await client.SendAsync(Post($"/accounts/{account.AccountId}/deposits", new MoneyRequest(99m), key));

        var ledger = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{account.AccountId}/ledger");

        reuse.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await reuse.Content.ReadAsStringAsync()).ShouldContain("idempotency.key_reuse");
        ledger!.Balance.ShouldBe(10m);
        ledger.Version.ShouldBe(1);
    }

    [Fact]
    public async Task Statement_spending_and_time_travel_are_served()
    {
        using var client = _factory.CreateClient();
        var account = await OpenAsync(client);
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        (await client.SendAsync(Post($"/accounts/{account.AccountId}/deposits", new MoneyRequest(500m), Guid.NewGuid().ToString()))).EnsureSuccessStatusCode();
        (await client.SendAsync(Post($"/accounts/{account.AccountId}/withdrawals", new MoneyRequest(120m), Guid.NewGuid().ToString()))).EnsureSuccessStatusCode();

        var statement = await Eventually.AsyncValue(async () =>
            await GetOrNull<StatementResponse>(client, $"/accounts/{account.AccountId}/statement") is { Lines.Count: 3 } s ? s : null);
        var month = DateTimeOffset.UtcNow.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
        var spending = await Eventually.AsyncValue(async () =>
            await GetOrNull<SpendingResponse>(client, $"/accounts/{account.AccountId}/spending/{month}") is { Spent: 120m } s ? s : null);
        var past = await client.GetFromJsonAsync<BalanceAtResponse>(
            $"/accounts/{account.AccountId}/balance-at?at={Uri.EscapeDataString(before.ToString("o", System.Globalization.CultureInfo.InvariantCulture))}");

        statement.Balance.ShouldBe(380m);
        spending.Spent.ShouldBe(120m);
        past!.Balance.ShouldBe(0m);
    }

    [Fact]
    public async Task Admin_rebuild_is_disabled_without_a_configured_key()
    {
        using var client = _factory.CreateClient();

        (await client.PostAsync("/admin/projections/accounts-read-model/rebuild", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Correlation_id_is_echoed_and_health_and_openapi_are_served()
    {
        using var client = _factory.CreateClient();

        var health = await client.GetAsync("/health");
        var openapi = await client.GetAsync("/openapi/v1.json");

        health.StatusCode.ShouldBe(HttpStatusCode.OK);
        openapi.StatusCode.ShouldBe(HttpStatusCode.OK);
        health.Headers.Contains("X-Correlation-Id").ShouldBeTrue();
    }

    [Fact]
    public async Task A_correlation_id_with_a_control_character_is_replaced_instead_of_echoed_and_a_clean_one_is_echoed_as_sent()
    {
        using var client = _factory.CreateClient();
        using var dirty = new HttpRequestMessage(HttpMethod.Get, "/health");
        dirty.Headers.TryAddWithoutValidation("X-Correlation-Id", "a\u0001b");
        using var clean = new HttpRequestMessage(HttpMethod.Get, "/health");
        clean.Headers.TryAddWithoutValidation("X-Correlation-Id", "corr-ok-1");

        var replaced = await client.SendAsync(dirty);
        var kept = await client.SendAsync(clean);

        replaced.StatusCode.ShouldBe(HttpStatusCode.OK);
        var id = replaced.Headers.GetValues("X-Correlation-Id").Single();
        id.ShouldNotBe("a\u0001b");
        Lab.SharedKernel.CorrelationContext.IsValid(id).ShouldBeTrue();
        kept.Headers.GetValues("X-Correlation-Id").Single().ShouldBe("corr-ok-1");
    }
}
