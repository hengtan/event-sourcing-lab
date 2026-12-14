using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Lab.Accounts.IntegrationTests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ContentionGroup
{
    public const string Name = "contention";
}

/// <summary>
/// Fires concurrent credits at one account over the real EventStoreDB and prints throughput, conflicts, retries and latency. The rate limit
/// and the write bulkhead are lifted so every request reaches the stream: what is measured is the expected-revision race, not admission.
/// The default size is 200, so the suite stays light; HOT_ACCOUNT_CREDITS=200,1000 runs the sizes the study doc reports. The numbers come from
/// whatever machine runs the test.
/// </summary>
[Collection(ContentionGroup.Name)]
public sealed class HotAccountContentionTests(ITestOutputHelper output)
{
    private const int Shards = 16;
    private const string AdminKey = "test-admin-key";

    private static readonly int[] Sizes = Environment.GetEnvironmentVariable("HOT_ACCOUNT_CREDITS") is { Length: > 0 } sizes
        ? [.. sizes.Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture))]
        : [200];

    private static WebApplicationFactory<Program> NewHost(params (string Key, string Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("EventStore:Provider", "EventStoreDb")
                .UseSetting("EventStore:ConnectionString", RequiresInfraFactAttribute.EventStoreConnection)
                .UseSetting("RateLimit:Global:Permit", "1000000")
                .UseSetting("RateLimit:Write:Permit", "1000000")
                .UseSetting("Capacity:WriteConcurrency", "100000")
                .UseSetting("Capacity:QueueWaitMs", "60000")
                .UseSetting("HotAccounts:SweepIntervalSeconds", "0")
                .UseSetting("Admin:ApiKey", AdminKey);
            foreach (var (key, value) in settings)
            {
                b.UseSetting(key, value);
            }
        });

    private static HttpRequestMessage Post(string url, object body, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return request;
    }

    private static async Task<Guid> OpenAsync(HttpClient client)
    {
        var open = await client.SendAsync(Post("/accounts", new OpenAccountRequest(Guid.NewGuid(), "BRL")));
        open.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await open.Content.ReadFromJsonAsync<AccountResponse>())!.AccountId;
    }

    private static async Task<T> WithHot<T>(WebApplicationFactory<Program> host, Func<HotAccounts, Task<T>> use)
    {
        using var scope = host.Services.CreateScope();
        return await use(scope.ServiceProvider.GetRequiredService<HotAccounts>());
    }

    private static async Task EnableHotAsync(WebApplicationFactory<Program> host, Guid id) =>
        (await WithHot(host, h => h.EnableAsync(id, Shards, default))).IsSuccess.ShouldBeTrue();

    public sealed record Run(string Mode, int Credits, int Accepted, int Conflicts, int Other, double Retries, double Seconds, double P50, double P95, double P99)
    {
        public double Throughput => Accepted / Seconds;

        public override string ToString() => string.Create(CultureInfo.InvariantCulture,
            $"{Mode,-22} n={Credits,5} accepted={Accepted,5} conflicts(409)={Conflicts,5} other={Other,3} retries={Retries,6} " +
            $"wall={Seconds,6:F2}s throughput={Throughput,7:F1}/s p50={P50,7:F1}ms p95={P95,7:F1}ms p99={P99,7:F1}ms");
    }

    private static double Percentile(List<double> sorted, double p) =>
        sorted.Count == 0 ? 0 : sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(p * sorted.Count) - 1)];

    private static async Task<Run> FireAsync(string mode, HttpClient client, Guid id, int credits)
    {
        using var metrics = new MetricRecorder();
        var latencies = new double[credits];
        var statuses = new HttpStatusCode[credits];
        var wall = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, credits).Select(async i =>
        {
            await Task.Yield();
            var started = Stopwatch.GetTimestamp();
            using var response = await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(1m)));
            latencies[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            statuses[i] = response.StatusCode;
        }));
        wall.Stop();

        var sorted = latencies.Order().ToList();
        var accepted = statuses.Count(s => s == HttpStatusCode.OK);
        var conflicts = statuses.Count(s => s == HttpStatusCode.Conflict);
        var retries = metrics.Sum("lab.aggregate.concurrency_retries");
        return new Run(mode, credits, accepted, conflicts, credits - accepted - conflicts, retries, wall.Elapsed.TotalSeconds,
            Percentile(sorted, 0.50), Percentile(sorted, 0.95), Percentile(sorted, 0.99));
    }

    [RequiresInfraFact(2113)]
    public async Task Concurrent_credits_on_one_account_stream_conflict_and_the_balance_counts_only_accepted_credits()
    {
        await using var host = NewHost();
        using var client = host.CreateClient();

        foreach (var credits in Sizes)
        {
            var id = await OpenAsync(client);
            var run = await FireAsync("cold", client, id, credits);
            output.WriteLine(run.ToString());

            run.Other.ShouldBe(0);
            (await client.GetFromJsonAsync<AccountResponse>($"/accounts/{id}/ledger"))!.Balance.ShouldBe(run.Accepted);
        }
    }

    /// <summary>Only the shards, with the same five immediate attempts an ordinary account gets and no queue per shard, to show what splitting alone buys.</summary>
    [RequiresInfraFact(2113)]
    public async Task Shards_alone_spread_the_race_and_the_balance_still_counts_only_accepted_credits()
    {
        await using var host = NewHost(("HotAccounts:CreditMaxAttempts", "5"), ("HotAccounts:CreditMaxBackoffMs", "0"), ("HotAccounts:QueuePerShard", "false"));
        using var client = host.CreateClient();

        foreach (var credits in Sizes)
        {
            var id = await OpenAsync(client);
            await EnableHotAsync(host, id);
            var run = await FireAsync($"hot k={Shards} 5 attempts", client, id, credits);
            output.WriteLine(run.ToString());

            run.Other.ShouldBe(0);
            (await client.GetFromJsonAsync<AccountResponse>($"/accounts/{id}/ledger"))!.Balance.ShouldBe(run.Accepted);
            (await WithHot(host, h => h.ReconcileAsync(id, default)))!.Healthy.ShouldBeTrue();
        }
    }

    [RequiresInfraFact(2113)]
    public async Task A_hot_account_accepts_every_concurrent_credit_and_its_shards_add_up_to_the_reported_balance()
    {
        await using var host = NewHost();
        using var client = host.CreateClient();

        foreach (var credits in Sizes)
        {
            var id = await OpenAsync(client);
            await EnableHotAsync(host, id);
            var run = await FireAsync($"hot k={Shards} default", client, id, credits);
            output.WriteLine(run.ToString());

            run.Accepted.ShouldBe(credits);
            var check = (await WithHot(host, h => h.ReconcileAsync(id, default)))!;
            check.Healthy.ShouldBeTrue(string.Join(", ", check.Problems));
            check.Reported.ShouldBe(credits);

            (await WithHot(host, h => h.SweepAsync(id, default))).Value.ShouldBe(credits);
            var swept = (await WithHot(host, h => h.ReconcileAsync(id, default)))!;
            swept.Primary.ShouldBe(credits);
            swept.Pending.ShouldBe(0m);
            (await client.GetFromJsonAsync<AccountResponse>($"/accounts/{id}/ledger"))!.Balance.ShouldBe(credits);
        }
    }

    /// <summary>
    /// The same race, now with payouts, retried credits and sweeps on a background timer, over the real event store. A checker reconciles the
    /// account while it runs, and half of the requests wait for its first sample so it always looks at least once mid-flight. Afterwards the
    /// read model, the journal and the event streams must all agree with what was accepted.
    /// </summary>
    [RequiresInfraFact(2113)]
    public Task Money_is_conserved_on_a_hot_account_under_concurrent_credits_payouts_retries_and_sweeps() => ConservedAsync(queuePerShard: true);

    /// <summary>Without the queue per shard every credit races the others on its shard, as writers in separate processes would.</summary>
    [RequiresInfraFact(2113)]
    public Task Money_is_conserved_when_credits_race_on_every_shard() => ConservedAsync(queuePerShard: false);

    private async Task ConservedAsync(bool queuePerShard)
    {
        await using var host = NewHost(("HotAccounts:SweepIntervalSeconds", "1"), ("HotAccounts:QueuePerShard", queuePerShard ? "true" : "false"));
        using var client = host.CreateClient();

        for (var iteration = 0; iteration < 3; iteration++)
        {
            var random = new Random(iteration);
            var id = await OpenAsync(client);
            (await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(100m)))).EnsureSuccessStatusCode();
            await EnableHotAsync(host, id);

            var credits = Enumerable.Range(0, 150).Select(i => (Key: Guid.NewGuid().ToString(), Amount: random.Next(1, 1000) / 100m)).ToList();
            var payouts = Enumerable.Range(0, 20).Select(i => (Key: Guid.NewGuid().ToString(), Amount: random.Next(100, 4000) / 100m)).ToList();
            var accepted = new ConcurrentDictionary<string, decimal>();
            var paid = new ConcurrentDictionary<string, decimal>();
            await using var checker = BackgroundSampler<HotReconciliation>.Start(async () => (await WithHot(host, h => h.ReconcileAsync(id, default)))!,
                TimeSpan.FromMilliseconds(100));
            Task Launch(int index, Func<Task> operation) => index % 2 == 0 ? operation() : checker.RunAfterFirstSampleAsync(operation);

            await Task.WhenAll(credits.SelectMany((c, i) => new[] { c, c }.Select(copy => Launch(i, async () =>
            {
                await Task.Yield();
                using var response = await client.SendAsync(Post($"/accounts/{id}/deposits", new MoneyRequest(copy.Amount), copy.Key));
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    accepted.TryAdd(copy.Key, copy.Amount);
                }
            }))).Concat(payouts.Select((p, i) => Launch(i, async () =>
            {
                await Task.Yield();
                using var response = await client.SendAsync(Post($"/accounts/{id}/withdrawals", new MoneyRequest(p.Amount), p.Key));
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    paid.TryAdd(p.Key, p.Amount);
                }
            }))));

            var sampledDuringWork = checker.Count;
            var samples = await checker.StopAsync();
            await WithHot(host, h => h.SweepAsync(id, default));

            var expected = 100m + accepted.Values.Sum() - paid.Values.Sum();
            var final = (await WithHot(host, h => h.ReconcileAsync(id, default)))!;
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"queue={queuePerShard} iteration {iteration}: credits accepted={accepted.Count}/150 payouts={paid.Count}/20 samples={samples.Count} balance={final.Reported}"));

            sampledDuringWork.ShouldBeGreaterThan(0);
            samples.Where(s => !s.Healthy).Select(s => string.Join(",", s.Problems)).ShouldBeEmpty();
            final.Healthy.ShouldBeTrue(string.Join(", ", final.Problems));
            final.LowestPrimary.ShouldBeGreaterThanOrEqualTo(0m);
            final.Reported.ShouldBe(expected);
            (await client.GetFromJsonAsync<AccountResponse>($"/accounts/{id}/ledger"))!.Balance.ShouldBe(expected);

            var read = await Eventually.AsyncValue(async () =>
                await client.GetFromJsonAsync<AccountResponse>($"/accounts/{id}") is { } r && r.Balance == expected ? r : null);
            read.Balance.ShouldBe(expected);
        }

        var report = await Eventually.AsyncValue(async () =>
        {
            using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/admin/reconciliation") { Headers = { { "X-Admin-Key", AdminKey } } });
            return await response.Content.ReadFromJsonAsync<ReconciliationResponse>() is { Healthy: true, Lagging: 0 } r ? r : null;
        });
        report.Balanced.ShouldBeTrue();
    }
}
