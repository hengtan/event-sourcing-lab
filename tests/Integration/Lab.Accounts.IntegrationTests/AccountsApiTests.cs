using System.Net;
using System.Net.Http.Json;
using Lab.Accounts.Contracts;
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
        var read = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{account.AccountId}");

        deposit.StatusCode.ShouldBe(HttpStatusCode.OK);
        withdraw.StatusCode.ShouldBe(HttpStatusCode.OK);
        read!.Balance.ShouldBe(8_500m);
        read.Version.ShouldBe(2);
    }

    [Fact]
    public async Task Replaying_a_write_with_the_same_idempotency_key_has_no_second_effect()
    {
        using var client = _factory.CreateClient();
        var account = await OpenAsync(client);
        var key = Guid.NewGuid().ToString();

        await client.SendAsync(Post($"/accounts/{account.AccountId}/deposits", new MoneyRequest(100m), key));
        await client.SendAsync(Post($"/accounts/{account.AccountId}/deposits", new MoneyRequest(100m), key));
        var read = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{account.AccountId}");

        read!.Balance.ShouldBe(100m);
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
}
