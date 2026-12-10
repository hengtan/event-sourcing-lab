using System.Diagnostics;
using System.Globalization;
using Lab.Accounts.Application;
using Lab.Accounts.Infrastructure;
using Lab.InMemory;
using Lab.Mongo;
using Lab.Projections;
using Lab.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using StackExchange.Redis;
using Xunit.Abstractions;

namespace Lab.Accounts.IntegrationTests;

public sealed class HotReadLatencyTests(ITestOutputHelper output)
{
    private const string Database = "lab_hot_read_latency";

    private sealed class NeverCache : IHotReadCache
    {
        public Task<AccountView?> GetAsync(Guid accountId, CancellationToken ct) => Task.FromResult<AccountView?>(null);

        public Task<bool> SetIfNewerAsync(AccountView view, CancellationToken ct) => Task.FromResult(false);
    }

    private static int Samples =>
        int.TryParse(Environment.GetEnvironmentVariable("LAB_BENCH_SAMPLES"), CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 300;

    private static async Task<double[]> MeasureAsync(AccountQueries queries, Guid id, int samples)
    {
        for (var i = 0; i < 50; i++)
        {
            await queries.GetAsync(id, default);
        }

        var millis = new double[samples];
        for (var i = 0; i < samples; i++)
        {
            var start = Stopwatch.GetTimestamp();
            var view = await queries.GetAsync(id, default);
            millis[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            view.ShouldNotBeNull();
        }

        Array.Sort(millis);
        return millis;
    }

    private static double Percentile(double[] sorted, double p) => sorted[(int)Math.Min(sorted.Length - 1, Math.Ceiling(p * sorted.Length) - 1)];

    private void Report(string label, double[] sorted) =>
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{label,-28} n={sorted.Length} mean={sorted.Average():F3}ms p50={Percentile(sorted, 0.50):F3}ms p95={Percentile(sorted, 0.95):F3}ms p99={Percentile(sorted, 0.99):F3}ms max={sorted[^1]:F3}ms"));

    [RequiresInfraFact(27017, 6379)]
    public async Task Reading_the_balance_from_the_cache_is_measured_against_reading_it_from_mongo()
    {
        var services = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddMongo(RequiresInfraFactAttribute.MongoConnection, Database)
            .AddMongoReadModel<AccountReadModel>(Database, "accounts")
            .BuildServiceProvider();
        var mongoStore = services.GetRequiredService<IReadModelStore<AccountReadModel>>();
        var id = Guid.NewGuid();
        var statement = Enumerable.Range(0, 200)
            .Select(i => new StatementLine("deposit", 10m, DateTimeOffset.UtcNow, $"ref-{i}", null, "MoneyDeposited", null, Guid.NewGuid().ToString(), i))
            .ToArray();
        var model = new AccountReadModel(id.ToString(), Guid.NewGuid(), "BRL", 2000m, 199, statement);
        await mongoStore.ApplyAsync("bench", 1, model.Id, _ => model, default);
        using var redis = ConnectionMultiplexer.Connect(RequiresInfraFactAttribute.RedisConnection);
        var options = HotReadCacheOptions.Default with { Ttl = TimeSpan.FromMinutes(5) };
        FailOpenHotReadCache Over(IHotReadCache inner) => new(inner, options, TimeProvider.System, NullLogger<FailOpenHotReadCache>.Instance);
        AccountQueries Queries(IHotReadCache inner) =>
            new(mongoStore, new InMemoryReadModelStore<MonthlySpending>(), new InMemoryReadModelStore<HolderAccount>(), Over(inner));
        var samples = Samples;

        var direct = await MeasureAsync(Queries(new NeverCache()), id, samples);
        var redisHit = await MeasureAsync(Queries(new RedisHotReadCache(redis, options)), id, samples);
        var memoryHit = await MeasureAsync(Queries(new InMemoryHotReadCache(options, TimeProvider.System)), id, samples);

        output.WriteLine($"Account read model with {statement.Length} statement lines, in-process calls, local single node, {samples} samples after 50 warm-up reads.");
        Report("mongo (cache bypassed)", direct);
        Report("redis cache hit", redisHit);
        Report("in-memory cache hit", memoryHit);
        await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(Database);
        redisHit.Length.ShouldBe(samples);
    }
}
