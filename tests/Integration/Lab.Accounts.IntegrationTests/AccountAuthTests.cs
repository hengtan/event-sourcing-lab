using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Accounts.Contracts;
using Lab.Auth;
using Lab.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lab.Accounts.IntegrationTests;

public sealed class AccountAuthTests : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly AuthSettings Settings = new(new string('s', 48));

    private readonly WebApplicationFactory<Program> _factory;

    public AccountAuthTests(WebApplicationFactory<Program> factory) =>
        _factory = factory.WithWebHostBuilder(b => b.UseSetting("Auth:SigningKey", Settings.SigningKey));

    private static string Token(string subject, string role = LabRoles.Customer, AuthSettings? settings = null, TimeSpan? lifetime = null, string? tenant = "default") =>
        new TokenIssuer(settings ?? Settings, TimeProvider.System).Issue(subject, role, lifetime ?? TimeSpan.FromMinutes(5), tenant).Value;

    private static HttpRequestMessage Request(HttpMethod method, string url, string? token, object? body = null, bool idempotent = false)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (idempotent)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        }

        return request;
    }

    private static async Task<(Guid Holder, Guid Account)> OpenAsync(HttpClient client)
    {
        var holder = Guid.NewGuid();
        var response = await client.SendAsync(Request(HttpMethod.Post, "/accounts", Token(holder.ToString()), new OpenAccountRequest(holder, "BRL"), idempotent: true));
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (holder, (await response.Content.ReadFromJsonAsync<AccountResponse>())!.AccountId);
    }

    [Fact]
    public async Task Without_a_token_every_account_route_is_a_401()
    {
        using var client = _factory.CreateClient();

        (await client.SendAsync(Request(HttpMethod.Get, $"/accounts/{Guid.NewGuid()}/ledger", null))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.SendAsync(Request(HttpMethod.Post, "/accounts", null, new OpenAccountRequest(Guid.NewGuid(), "BRL"), idempotent: true))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_holder_reads_and_writes_its_own_account()
    {
        using var client = _factory.CreateClient();
        var (holder, account) = await OpenAsync(client);
        var token = Token(holder.ToString());

        var deposit = await client.SendAsync(Request(HttpMethod.Post, $"/accounts/{account}/deposits", token, new MoneyRequest(100m), idempotent: true));
        var ledger = await client.SendAsync(Request(HttpMethod.Get, $"/accounts/{account}/ledger", token));

        deposit.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ledger.Content.ReadFromJsonAsync<AccountResponse>())!.Balance.ShouldBe(100m);
    }

    [Fact]
    public async Task A_customer_lists_only_the_accounts_it_holds()
    {
        using var client = _factory.CreateClient();
        var (holder, first) = await OpenAsync(client);
        var second = (await (await client.SendAsync(Request(HttpMethod.Post, "/accounts", Token(holder.ToString()), new OpenAccountRequest(holder, "BRL"), idempotent: true))).Content.ReadFromJsonAsync<AccountResponse>())!.AccountId;
        await OpenAsync(client);

        var listed = await Eventually.AsyncValue(async () =>
        {
            var response = await client.SendAsync(Request(HttpMethod.Get, "/accounts", Token(holder.ToString())));
            var body = await response.Content.ReadFromJsonAsync<AccountListResponse>();
            return body is { Accounts.Count: 2 } ? body : null;
        });

        listed.Accounts.Select(a => a.AccountId).OrderBy(x => x).ShouldBe(new[] { first, second }.OrderBy(x => x));
    }

    [Fact]
    public async Task A_customer_with_no_accounts_gets_an_empty_list_not_an_error()
    {
        using var client = _factory.CreateClient();

        var response = await client.SendAsync(Request(HttpMethod.Get, "/accounts", Token(Guid.NewGuid().ToString())));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<AccountListResponse>())!.Accounts.ShouldBeEmpty();
    }

    [Fact]
    public async Task Another_customer_gets_a_403_on_reads_and_on_writes_and_the_money_does_not_move()
    {
        using var client = _factory.CreateClient();
        var (holder, account) = await OpenAsync(client);
        await client.SendAsync(Request(HttpMethod.Post, $"/accounts/{account}/deposits", Token(holder.ToString()), new MoneyRequest(100m), idempotent: true));
        var intruder = Token(Guid.NewGuid().ToString());

        var read = await client.SendAsync(Request(HttpMethod.Get, $"/accounts/{account}/ledger", intruder));
        var statement = await client.SendAsync(Request(HttpMethod.Get, $"/accounts/{account}/statement", intruder));
        var steal = await client.SendAsync(Request(HttpMethod.Post, $"/accounts/{account}/withdrawals", intruder, new MoneyRequest(60m), idempotent: true));
        var problem = await steal.Content.ReadFromJsonAsync<Dictionary<string, object>>();

        read.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        statement.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        steal.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        problem!["title"].ToString().ShouldBe("account.forbidden");
        var after = await client.SendAsync(Request(HttpMethod.Get, $"/accounts/{account}/ledger", Token(holder.ToString())));
        (await after.Content.ReadFromJsonAsync<AccountResponse>())!.Balance.ShouldBe(100m);
    }

    [Fact]
    public async Task An_account_cannot_be_opened_for_somebody_else()
    {
        using var client = _factory.CreateClient();

        var response = await client.SendAsync(Request(
            HttpMethod.Post, "/accounts", Token(Guid.NewGuid().ToString()), new OpenAccountRequest(Guid.NewGuid(), "BRL"), idempotent: true));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_service_token_may_act_on_any_account_because_the_transfer_saga_needs_to()
    {
        using var client = _factory.CreateClient();
        var (_, account) = await OpenAsync(client);

        var deposit = await client.SendAsync(Request(HttpMethod.Post, $"/accounts/{account}/deposits", Token("transfers", LabRoles.Service), new MoneyRequest(30m), idempotent: true));

        deposit.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Forged_expired_or_wrongly_signed_tokens_are_a_401()
    {
        using var client = _factory.CreateClient();
        var (holder, account) = await OpenAsync(client);
        var url = $"/accounts/{account}/ledger";

        var expired = Token(holder.ToString(), lifetime: TimeSpan.FromMinutes(-5));
        var wrongKey = Token(holder.ToString(), settings: new AuthSettings(new string('x', 48)));
        var wrongAudience = Token(holder.ToString(), settings: Settings with { Audience = "somebody-else" });
        var tampered = Token(holder.ToString())[..^3] + "abc";
        var noRole = Token(holder.ToString(), role: "guest");

        foreach (var token in new[] { expired, wrongKey, wrongAudience, tampered })
        {
            (await client.SendAsync(Request(HttpMethod.Get, url, token))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        (await client.SendAsync(Request(HttpMethod.Get, url, noRole))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Health_and_the_published_contract_stay_open_without_a_token()
    {
        using var client = _factory.CreateClient();

        (await client.GetAsync("/health")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync("/openapi/v1.json")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}
