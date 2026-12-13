using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Projections;
using Lab.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// X-Min-Revision over EventStoreDB and MongoDB for real. The account read model store is wrapped so a test can slow or stop
/// the projection for its own account only, while the rest of the shared history keeps projecting at full speed.
/// </summary>
public sealed class ReadYourWritesTests
{
    private sealed class ProjectionBrake
    {
        public ConcurrentDictionary<string, TimeSpan> Lag { get; } = new();

        public ConcurrentDictionary<string, TaskCompletionSource> Stopped { get; } = new();
    }

    private sealed class BrakedStore(IReadModelStore<AccountReadModel> inner, ProjectionBrake brake) : IReadModelStore<AccountReadModel>
    {
        public Task<AccountReadModel?> GetAsync(string id, CancellationToken ct) => inner.GetAsync(id, ct);

        public Task<IReadOnlyList<AccountReadModel>> ListAsync(string idPrefix, CancellationToken ct) => inner.ListAsync(idPrefix, ct);

        public async Task ApplyAsync(string projection, long position, string id, Func<AccountReadModel?, AccountReadModel> fold, CancellationToken ct)
        {
            if (brake.Stopped.TryGetValue(id, out var gate))
            {
                await gate.Task.WaitAsync(ct);
            }

            if (brake.Lag.TryGetValue(id, out var lag))
            {
                await Task.Delay(lag, ct);
            }

            await inner.ApplyAsync(projection, position, id, fold, ct);
        }

        public Task CheckpointAsync(string projection, long position, CancellationToken ct) => inner.CheckpointAsync(projection, position, ct);

        public Task<long?> GetCheckpointAsync(string projection, CancellationToken ct) => inner.GetCheckpointAsync(projection, ct);

        public Task ResetAsync(string projection, CancellationToken ct) => inner.ResetAsync(projection, ct);
    }

    private static WebApplicationFactory<Program> NewHost(string database, ProjectionBrake brake, bool redis = false, int maxWaitMs = 1000) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("EventStore:Provider", "EventStoreDb")
            .UseSetting("EventStore:ConnectionString", RequiresInfraFactAttribute.EventStoreConnection)
            .UseSetting("Mongo:ConnectionString", RequiresInfraFactAttribute.MongoConnection)
            .UseSetting("Mongo:Database", database)
            .UseSetting("Kafka:BootstrapServers", string.Empty)
            .UseSetting("Redis:ConnectionString", redis ? RequiresInfraFactAttribute.RedisConnection : string.Empty)
            .UseSetting("ReadYourWrites:MaxWaitMilliseconds", maxWaitMs.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .ConfigureTestServices(services =>
            {
                var original = services.Last(d => d.ServiceType == typeof(IReadModelStore<AccountReadModel>));
                services.Remove(original);
                services.AddSingleton<IReadModelStore<AccountReadModel>>(sp =>
                    new BrakedStore((IReadModelStore<AccountReadModel>)original.ImplementationFactory!(sp), brake));
            }));

    private static string NewDatabase() => "lab_test_" + Guid.NewGuid().ToString("N")[..12];

    private static HttpRequestMessage Post(string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    private static HttpRequestMessage Get(string url, string? minRevision = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (minRevision is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Min-Revision", minRevision);
        }

        return request;
    }

    private static async Task<AccountResponse> WriteAsync(HttpClient client, string url, object body)
    {
        var response = await client.SendAsync(Post(url, body));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AccountResponse>())!;
    }

    private static async Task<Guid> OpenProjectedAsync(HttpClient client)
    {
        var opened = await WriteAsync(client, "/accounts", new OpenAccountRequest(Guid.NewGuid(), "BRL"));
        await Eventually.AsyncValue(async () =>
            (await client.SendAsync(Get($"/accounts/{opened.AccountId}"))).StatusCode == HttpStatusCode.OK ? opened : null);
        return opened.AccountId;
    }

    private static async Task<string> TitleAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString()!;

    [RequiresInfraFact(2113, 27017)]
    public Task A_read_with_the_revision_of_a_deposit_sees_the_new_balance_while_the_projection_lags() => LaggingProjectionAsync(redis: false);

    [RequiresInfraFact(2113, 27017, 6379)]
    public Task The_wait_holds_with_the_redis_notifier_switched_on() => LaggingProjectionAsync(redis: true);

    private static async Task LaggingProjectionAsync(bool redis)
    {
        var database = NewDatabase();
        var brake = new ProjectionBrake();
        await using var host = NewHost(database, brake, redis, maxWaitMs: 3000);
        using var client = host.CreateClient();
        var id = await OpenProjectedAsync(client);
        brake.Lag[id.ToString()] = TimeSpan.FromMilliseconds(600);

        var deposit = await WriteAsync(client, $"/accounts/{id}/deposits", new MoneyRequest(250m));
        var stale = await client.GetFromJsonAsync<AccountResponse>($"/accounts/{id}");
        var watch = Stopwatch.StartNew();
        var fresh = await client.SendAsync(Get($"/accounts/{id}", deposit.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var waited = watch.Elapsed;

        stale!.Balance.ShouldBe(0m, "without the header the lagging projection still shows the old balance");
        fresh.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = (await fresh.Content.ReadFromJsonAsync<AccountResponse>())!;
        body.Balance.ShouldBe(250m);
        body.Version.ShouldBeGreaterThanOrEqualTo(deposit.Version);
        waited.ShouldBeGreaterThan(TimeSpan.FromMilliseconds(100), "the read really waited for the projection");
        waited.ShouldBeLessThan(TimeSpan.FromMilliseconds(3000 + 500));

        var withdrawal = await WriteAsync(client, $"/accounts/{id}/withdrawals", new MoneyRequest(50m));
        var statement = await client.SendAsync(Get($"/accounts/{id}/statement", withdrawal.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        statement.StatusCode.ShouldBe(HttpStatusCode.OK);
        var lines = (await statement.Content.ReadFromJsonAsync<StatementResponse>())!;
        lines.Balance.ShouldBe(200m);
        lines.Lines.Select(l => l.Kind).ShouldBe(["account-opened", "deposit", "withdrawal"]);
        await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(database);
    }

    [RequiresInfraFact(2113, 27017)]
    public async Task A_stopped_projection_answers_409_with_retry_after_at_the_bound_and_serves_again_once_it_resumes()
    {
        var database = NewDatabase();
        var brake = new ProjectionBrake();
        await using var host = NewHost(database, brake, maxWaitMs: 800);
        using var client = host.CreateClient();
        var id = await OpenProjectedAsync(client);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        brake.Stopped[id.ToString()] = gate;

        var deposit = await WriteAsync(client, $"/accounts/{id}/deposits", new MoneyRequest(90m));
        var revision = deposit.Version.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var watch = Stopwatch.StartNew();
        var behind = await client.SendAsync(Get($"/accounts/{id}", revision));
        var waited = watch.Elapsed;
        var statementBehind = await client.SendAsync(Get($"/accounts/{id}/statement", revision));

        behind.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        behind.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(1));
        var problem = await behind.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("title").GetString().ShouldBe("projection.behind");
        problem.GetProperty("minRevision").GetInt64().ShouldBe(deposit.Version);
        problem.GetProperty("currentRevision").GetInt64().ShouldBe(0);
        waited.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(700));
        waited.ShouldBeLessThan(TimeSpan.FromMilliseconds(800 + 1000));
        statementBehind.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        brake.Stopped.TryRemove(id.ToString(), out _);
        gate.SetResult();
        var resumed = await client.SendAsync(Get($"/accounts/{id}", revision));
        resumed.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await resumed.Content.ReadFromJsonAsync<AccountResponse>())!.Balance.ShouldBe(90m);
        await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(database);
    }

    [RequiresInfraFact(2113, 27017)]
    public async Task A_revision_never_written_and_a_malformed_header_are_400_at_once_and_an_unknown_account_is_404()
    {
        var database = NewDatabase();
        await using var host = NewHost(database, new ProjectionBrake(), maxWaitMs: 5000);
        using var client = host.CreateClient();
        var id = await OpenProjectedAsync(client);

        var watch = Stopwatch.StartNew();
        var future = await client.SendAsync(Get($"/accounts/{id}", "99"));
        var elapsed = watch.Elapsed;
        var junk = await client.SendAsync(Get($"/accounts/{id}/statement", "abc"));
        var negative = await client.SendAsync(Get($"/accounts/{id}", "-1"));
        var unknown = await client.SendAsync(Get($"/accounts/{Guid.NewGuid()}", "0"));

        future.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await TitleAsync(future)).ShouldBe("read.revision_not_written");
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
        junk.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await TitleAsync(junk)).ShouldBe("read.invalid_min_revision");
        negative.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(database);
    }
}
