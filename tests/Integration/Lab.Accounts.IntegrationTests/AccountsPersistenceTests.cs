using System.Net;
using System.Net.Http.Json;
using Lab.Accounts.Contracts;
using Lab.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lab.Accounts.IntegrationTests;

public class AccountsPersistenceTests
{
    private static WebApplicationFactory<Program> NewHost() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("EventStore:Provider", "EventStoreDb")
            .UseSetting("EventStore:ConnectionString", RequiresInfraFactAttribute.EventStoreConnection));

    private static HttpRequestMessage Post(string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    [RequiresInfraFact(2113)]
    public async Task Account_survives_a_full_restart_of_the_service()
    {
        Guid id;
        await using (var first = NewHost())
        {
            using var client = first.CreateClient();
            var open = await client.SendAsync(Post("/accounts", new OpenAccountRequest(Guid.NewGuid(), "BRL")));
            open.StatusCode.ShouldBe(HttpStatusCode.Created);
            id = (await open.Content.ReadFromJsonAsync<AccountResponse>())!.AccountId;

            (await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(10_000m)))).EnsureSuccessStatusCode();
            (await client.SendAsync(Post($"/accounts/{id}/withdrawals", new MoneyRequest(1_500m)))).EnsureSuccessStatusCode();
        }

        await using var second = NewHost();
        using var reader = second.CreateClient();
        var restored = await reader.GetFromJsonAsync<AccountResponse>($"/accounts/{id}/ledger");

        restored!.Balance.ShouldBe(8_500m);
        restored.Version.ShouldBe(2);
    }

    [RequiresInfraFact(2113)]
    public async Task Concurrent_withdrawals_over_the_real_event_store_never_overdraw()
    {
        await using var host = NewHost();
        using var client = host.CreateClient();
        var open = await client.SendAsync(Post("/accounts", new OpenAccountRequest(Guid.NewGuid(), "BRL")));
        var id = (await open.Content.ReadFromJsonAsync<AccountResponse>())!.AccountId;
        (await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(100m)))).EnsureSuccessStatusCode();

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            client.SendAsync(Post($"/accounts/{id}/withdrawals", new MoneyRequest(30m)))));

        var statuses = string.Join(", ", responses.Select(r => (int)r.StatusCode).Order());
        responses.Count(r => r.StatusCode == HttpStatusCode.OK).ShouldBe(3, $"statuses were [{statuses}]");
        responses.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity).ShouldBe(1, $"statuses were [{statuses}]");
        (await client.GetFromJsonAsync<AccountResponse>($"/accounts/{id}/ledger"))!.Balance.ShouldBe(10m);
    }
}
