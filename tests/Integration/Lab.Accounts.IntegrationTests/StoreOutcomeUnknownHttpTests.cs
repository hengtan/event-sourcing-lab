using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.InMemory;
using Lab.SharedKernel;
using Lab.Web;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// The case the executor cannot settle on its own: the append lands but its answer is lost, and the event store then stops answering reads
/// of that stream too, so the reload that would find the deposit fails. The request must answer 503 store.outcome_unknown with Retry-After,
/// never a bare 500, and the repeat with the same Idempotency-Key must run again and answer 200 without a second deposit.
/// </summary>
public sealed class StoreOutcomeUnknownHttpTests
{
    private sealed class StoreGoesSilent(IEventStore inner) : IEventStore
    {
        private StreamId? _armed;
        private StreamId? _silent;
        private StreamId? _silencedAfterWrite;

        public void Arm(StreamId stream) => _armed = stream;

        public void SilenceAfterNextWrite(StreamId stream) => _silencedAfterWrite = stream;

        public void Heal() => _silent = null;

        public void Silence(StreamId stream) => _silent = stream;

        public Task<IReadOnlyList<StoredEvent>> ReadStreamAsync(StreamId stream, long fromRevision, CancellationToken ct) =>
            stream == _silent ? throw new StoreUnavailableException($"Reading stream '{stream}' timed out.") : inner.ReadStreamAsync(stream, fromRevision, ct);

        public Task<StoredEvent?> ReadLastAsync(StreamId stream, CancellationToken ct) => inner.ReadLastAsync(stream, ct);

        public async Task<long> AppendAsync(StreamId stream, ExpectedRevision expected, IReadOnlyList<NewEvent> events, CancellationToken ct)
        {
            var revision = await inner.AppendAsync(stream, expected, events, ct);
            if (stream == _armed)
            {
                _armed = null;
                _silent = stream;
                throw new AppendOutcomeUnknownException(stream, expected);
            }

            if (stream == _silencedAfterWrite)
            {
                _silencedAfterWrite = null;
                _silent = stream;
            }

            return revision;
        }
    }

    private static HttpRequestMessage Post(string url, object body, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key);
        return request;
    }

    private static WebApplicationFactory<Program> SilentStoreFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IEventStore>(sp => new StoreGoesSilent(sp.GetRequiredService<InMemoryEventStore>())));
            services.Replace(ServiceDescriptor.Singleton(UnknownOutcomeBudget.Default with { MinBackoff = TimeSpan.Zero, MaxBackoff = TimeSpan.Zero }));
        }));

    [Fact]
    public async Task A_deposit_whose_outcome_stays_unknown_answers_503_and_its_repeat_answers_200_without_a_second_deposit()
    {
        await using var factory = SilentStoreFactory();
        using var client = factory.CreateClient();
        var store = (StoreGoesSilent)factory.Services.GetRequiredService<IEventStore>();
        var memory = factory.Services.GetRequiredService<InMemoryEventStore>();
        var opened = await client.SendAsync(Post("/accounts", new OpenAccountRequest(Guid.NewGuid(), "BRL"), Guid.NewGuid().ToString()));
        opened.StatusCode.ShouldBe(HttpStatusCode.Created);
        var id = (await opened.Content.ReadFromJsonAsync<AccountResponse>())!.AccountId;
        var stream = StreamId.For(Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory, id);
        var key = Guid.NewGuid().ToString();
        store.Arm(stream);

        var first = await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(6.83m), key));

        first.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        var problem = await first.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("title").GetString().ShouldBe(StoreOutcomeUnknownException.Code);
        problem.GetProperty("detail").GetString().ShouldBe(StoreOutcomeUnknownHandler.SettledDetail);
        var seconds = first.Headers.RetryAfter!.Delta!.Value.TotalSeconds;
        seconds.ShouldBeInRange(1, 30);
        problem.GetProperty("retryAfterSeconds").GetInt32().ShouldBe((int)seconds);
        (await memory.ReadStreamAsync(stream, 0, default)).Count(e => e.Data is MoneyDeposited).ShouldBe(1);

        store.Heal();
        var repeat = await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(6.83m), key));

        repeat.StatusCode.ShouldBe(HttpStatusCode.OK);
        repeat.Headers.Contains("Idempotency-Replayed").ShouldBeFalse();
        (await repeat.Content.ReadFromJsonAsync<AccountResponse>())!.Balance.ShouldBe(6.83m);
        (await memory.ReadStreamAsync(stream, 0, default)).Count(e => e.Data is MoneyDeposited).ShouldBe(1);
    }

    [Fact]
    public async Task Every_keyed_write_documents_store_outcome_unknown_on_its_503()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        var live = System.Text.Json.Nodes.JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"))!;

        foreach (var path in new[] { "/accounts/{id}/deposits", "/accounts/{id}/withdrawals", "/accounts/{id}/card-purchases" })
        {
            var unavailable = live["paths"]![path]!["post"]!["responses"]!["503"];
            unavailable.ShouldNotBeNull($"{path} must document its 503");
            unavailable["headers"]?["Retry-After"].ShouldNotBeNull($"{path} must advertise Retry-After on its 503");
            unavailable["description"]!.GetValue<string>().ShouldContain(StoreOutcomeUnknownException.Code);
        }
    }

    [Fact]
    public async Task A_deposit_whose_first_read_goes_unanswered_answers_503_store_unavailable_with_a_detail_about_the_read()
    {
        await using var factory = SilentStoreFactory();
        using var client = factory.CreateClient();
        var store = (StoreGoesSilent)factory.Services.GetRequiredService<IEventStore>();
        var memory = factory.Services.GetRequiredService<InMemoryEventStore>();
        var opened = await client.SendAsync(Post("/accounts", new OpenAccountRequest(Guid.NewGuid(), "BRL"), Guid.NewGuid().ToString()));
        var id = (await opened.Content.ReadFromJsonAsync<AccountResponse>())!.AccountId;
        var stream = StreamId.For(Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory, id);
        var key = Guid.NewGuid().ToString();
        store.Silence(stream);

        var first = await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(6.83m), key));

        first.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        first.Headers.RetryAfter.ShouldNotBeNull();
        var problem = await first.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("title").GetString().ShouldBe(StoreUnavailableException.Code);
        var detail = problem.GetProperty("detail").GetString()!;
        detail.ShouldBe(StoreOutcomeUnknownHandler.ReadDetail);
        detail.ShouldNotContain("write");
        detail.ShouldNotContain("applied");
        (await memory.ReadStreamAsync(stream, 0, default)).Count(e => e.Data is MoneyDeposited).ShouldBe(0);

        store.Heal();
        var repeat = await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(6.83m), key));

        repeat.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await memory.ReadStreamAsync(stream, 0, default)).Count(e => e.Data is MoneyDeposited).ShouldBe(1);
    }

    [Fact]
    public async Task A_deposit_applied_whose_response_read_goes_unanswered_answers_503_store_outcome_unknown_and_its_repeat_replays_the_result()
    {
        await using var factory = SilentStoreFactory();
        using var client = factory.CreateClient();
        var store = (StoreGoesSilent)factory.Services.GetRequiredService<IEventStore>();
        var memory = factory.Services.GetRequiredService<InMemoryEventStore>();
        var opened = await client.SendAsync(Post("/accounts", new OpenAccountRequest(Guid.NewGuid(), "BRL"), Guid.NewGuid().ToString()));
        var id = (await opened.Content.ReadFromJsonAsync<AccountResponse>())!.AccountId;
        var stream = StreamId.For(Lab.Accounts.Application.ServiceCollectionExtensions.StreamCategory, id);
        var key = Guid.NewGuid().ToString();
        store.SilenceAfterNextWrite(stream);

        var first = await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(6.83m), key));

        first.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        first.Headers.RetryAfter.ShouldNotBeNull();
        var problem = await first.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("title").GetString().ShouldBe(StoreOutcomeUnknownException.Code);
        problem.GetProperty("detail").GetString().ShouldBe(StoreOutcomeUnknownHandler.SettledDetail);
        (await memory.ReadStreamAsync(stream, 0, default)).Count(e => e.Data is MoneyDeposited).ShouldBe(1);

        store.Heal();
        var repeat = await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(6.83m), key));

        repeat.StatusCode.ShouldBe(HttpStatusCode.OK);
        repeat.Headers.Contains("Idempotency-Replayed").ShouldBeTrue();
        (await repeat.Content.ReadFromJsonAsync<AccountResponse>())!.Balance.ShouldBe(6.83m);
        (await memory.ReadStreamAsync(stream, 0, default)).Count(e => e.Data is MoneyDeposited).ShouldBe(1);
    }

    [Fact]
    public async Task Only_the_writes_checked_to_settle_on_repeat_promise_it_in_their_503()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        var live = System.Text.Json.Nodes.JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"))!;
        const string promise = "never applies it twice";

        foreach (var path in new[] { "/accounts/{id}/deposits", "/accounts/{id}/withdrawals", "/accounts/{id}/card-purchases" })
        {
            var description = live["paths"]![path]!["post"]!["responses"]!["503"]!["description"]!.GetValue<string>();
            description.ShouldContain(promise);
            description.ShouldContain(StoreUnavailableException.Code);
        }

        var opening = live["paths"]!["/accounts"]!["post"]!["responses"]!["503"]!["description"]!.GetValue<string>();
        opening.ShouldContain(StoreOutcomeUnknownException.Code);
        opening.ShouldContain(StoreUnavailableException.Code);
        opening.ShouldNotContain(promise);
    }
}
