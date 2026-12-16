using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Application;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// A key whose first attempt still holds the reservation answers 409 idempotency.in_progress. The client needs to know when to try again,
/// so the answer carries Retry-After and the contract says so. The second attempt never runs: no account is opened behind the 409.
/// </summary>
public sealed class IdempotencyInProgressTests
{
    private sealed class AlwaysInProgress : IIdempotencyStore
    {
        public Task<IdempotencyBegin> BeginAsync(string scope, string key, string requestHash, CancellationToken ct) =>
            Task.FromResult(new IdempotencyBegin(IdempotencyState.InProgress));

        public Task CompleteAsync(string scope, string key, string payload, CancellationToken ct) => Task.CompletedTask;

        public Task AbortAsync(string scope, string key, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_key_still_in_progress_answers_409_with_retry_after()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Singleton<IIdempotencyStore>(new AlwaysInProgress()))));
        using var client = factory.CreateClient();
        var holder = Guid.NewGuid();
        var key = Guid.NewGuid().ToString();
        var request = new HttpRequestMessage(HttpMethod.Post, "/accounts") { Content = JsonContent.Create(new OpenAccountRequest(holder, "BRL")) };
        request.Headers.Add("Idempotency-Key", key);

        var response = await client.SendAsync(request);
        var opened = await client.GetAsync($"/accounts/{OpenAccountHandler.IdFor("default", holder, key)}/ledger");

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("title").GetString().ShouldBe("idempotency.in_progress");
        var seconds = response.Headers.RetryAfter!.Delta!.Value.TotalSeconds;
        seconds.ShouldBeInRange(1, 30);
        problem.GetProperty("retryAfterSeconds").GetInt32().ShouldBe((int)seconds);
        opened.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Every_keyed_write_advertises_retry_after_on_its_409()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        var live = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"))!;

        foreach (var path in new[] { "/accounts", "/accounts/{id}/deposits", "/accounts/{id}/withdrawals", "/accounts/{id}/card-purchases" })
        {
            var conflict = live["paths"]![path]!["post"]!["responses"]!["409"];
            conflict.ShouldNotBeNull($"{path} must document its 409");
            conflict["headers"]?["Retry-After"].ShouldNotBeNull($"{path} must advertise Retry-After on its 409");
            conflict["description"]!.GetValue<string>().ShouldContain("idempotency.in_progress");
        }
    }
}
