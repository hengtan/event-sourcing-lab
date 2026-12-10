using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Accounts.Contracts;
using Lab.Auth;
using Lab.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lab.Accounts.IntegrationTests;

public sealed class KeycloakTests : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly AuthSettings Internal = new(new string('k', 48));
    private static readonly Guid Ana = Guid.Parse("7a1d3c10-0000-4000-8000-000000000001");

    private readonly WebApplicationFactory<Program> _factory;

    public KeycloakTests(WebApplicationFactory<Program> factory) =>
        _factory = factory.WithWebHostBuilder(b => b
            .UseSetting("Auth:SigningKey", Internal.SigningKey)
            .UseSetting("Auth:Authority", Environment.GetEnvironmentVariable(RequiresKeycloakFactAttribute.Variable) is { Length: > 0 }
                ? RequiresKeycloakFactAttribute.Authority
                : "http://localhost:8180/realms/lab")
            .UseSetting("Auth:Audience", "lab")
            .UseSetting("Auth:RequireHttpsMetadata", "false"));

    private static HttpRequestMessage Request(HttpMethod method, string url, string? token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (method == HttpMethod.Post)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        }

        return request;
    }

    [RequiresKeycloakFact]
    public async Task A_keycloak_customer_opens_an_account_in_her_own_bank_and_reads_it_back()
    {
        using var client = _factory.CreateClient();
        var token = await RequiresKeycloakFactAttribute.TokenAsync("ana-uk");

        var opened = await client.SendAsync(Request(HttpMethod.Post, "/accounts", token, new OpenAccountRequest(Ana, "GBP")));

        opened.StatusCode.ShouldBe(HttpStatusCode.Created);
        var account = (await opened.Content.ReadFromJsonAsync<AccountResponse>())!;
        account.TenantId.ShouldBe("uk");
        (await client.SendAsync(Request(HttpMethod.Get, $"/accounts/{account.AccountId}", token))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [RequiresKeycloakFact]
    public async Task A_keycloak_customer_cannot_open_an_account_for_someone_else()
    {
        using var client = _factory.CreateClient();
        var token = await RequiresKeycloakFactAttribute.TokenAsync("ana-uk");

        var response = await client.SendAsync(Request(HttpMethod.Post, "/accounts", token, new OpenAccountRequest(Guid.NewGuid(), "GBP")));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [RequiresKeycloakFact]
    public async Task A_customer_of_another_bank_gets_a_404_identical_to_a_missing_account()
    {
        using var client = _factory.CreateClient();
        var ana = await RequiresKeycloakFactAttribute.TokenAsync("ana-uk");
        var bruno = await RequiresKeycloakFactAttribute.TokenAsync("bruno-us");
        var opened = await client.SendAsync(Request(HttpMethod.Post, "/accounts", ana, new OpenAccountRequest(Ana, "GBP")));
        var account = (await opened.Content.ReadFromJsonAsync<AccountResponse>())!;

        var foreign = await client.SendAsync(Request(HttpMethod.Get, $"/accounts/{account.AccountId}", bruno));
        var missing = await client.SendAsync(Request(HttpMethod.Get, $"/accounts/{Guid.NewGuid()}", bruno));

        foreign.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await foreign.Content.ReadAsStringAsync()).ShouldContain("aggregate.not_found");
    }

    [RequiresKeycloakFact]
    public async Task A_request_without_a_token_or_with_a_garbage_token_is_unauthorized()
    {
        using var client = _factory.CreateClient();

        (await client.SendAsync(Request(HttpMethod.Post, "/accounts", null, new OpenAccountRequest(Ana, "GBP")))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.SendAsync(Request(HttpMethod.Post, "/accounts", "not.a.token", new OpenAccountRequest(Ana, "GBP")))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [RequiresKeycloakFact]
    public async Task Internal_service_tokens_keep_working_next_to_keycloak_tokens()
    {
        using var client = _factory.CreateClient();
        var internalToken = new TokenIssuer(Internal, TimeProvider.System).Issue("transfers", LabRoles.Service, TimeSpan.FromMinutes(5), null).Value;

        var response = await client.SendAsync(Request(HttpMethod.Post, "/accounts", internalToken, new OpenAccountRequest(Guid.NewGuid(), "GBP")));

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
    }
}
