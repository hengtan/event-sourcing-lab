using Lab.Application;
using Lab.Mongo;
using Lab.TestSupport;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// The retention of the Accounts idempotency keys against a real Mongo: a stored result carries an expiry as a BSON date under a TTL index,
/// so Mongo removes it once the retention ends, and a key still in progress carries none, so the TTL monitor can never remove it.
/// </summary>
public sealed class MongoIdempotencyRetentionTests : IAsyncLifetime, IDisposable
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string _database = "lab_test_" + Guid.NewGuid().ToString("N")[..12];
    private readonly MongoClient _mongo = new(RequiresInfraFactAttribute.MongoConnection);

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _mongo.DropDatabaseAsync(_database);

    public void Dispose() => _mongo.Dispose();

    private IMongoCollection<BsonDocument> Documents => _mongo.GetDatabase(_database).GetCollection<BsonDocument>("idempotency");

    private async Task<BsonDocument> Document(string key) =>
        await Documents.Find(Builders<BsonDocument>.Filter.Eq("_id", $"scope|{key}")).SingleAsync();

    [RequiresInfraFact(27017)]
    public async Task A_stored_result_expires_after_the_retention_under_a_TTL_index_and_a_key_in_progress_never_does()
    {
        var store = new MongoIdempotencyStore(_mongo, _database, new Clock(Now));

        (await store.BeginAsync("scope", "done", "h", CancellationToken.None)).State.ShouldBe(IdempotencyState.Started);
        await store.CompleteAsync("scope", "done", "42", CancellationToken.None);
        (await store.BeginAsync("scope", "busy", "h", CancellationToken.None)).State.ShouldBe(IdempotencyState.Started);

        var done = await Document("done");
        done["ExpiresAt"].BsonType.ShouldBe(BsonType.DateTime);
        done["ExpiresAt"].ToUniversalTime().ShouldBe((Now + MongoIdempotencyStore.DefaultRetention).UtcDateTime);
        (await Document("busy")).Contains("ExpiresAt").ShouldBeFalse();

        var indexes = await (await Documents.Indexes.ListAsync()).ToListAsync();
        var ttl = indexes.Single(i => i["name"] == MongoIdempotencyStore.ExpiryIndexName);
        ttl["key"].AsBsonDocument.Names.ShouldBe(["ExpiresAt"]);
        ttl["expireAfterSeconds"].ToInt64().ShouldBe(0);
    }

    [RequiresInfraFact(27017)]
    public async Task The_retention_is_configurable()
    {
        var store = new MongoIdempotencyStore(_mongo, _database, new Clock(Now), TimeSpan.FromDays(7));

        await store.BeginAsync("scope", "week", "h", CancellationToken.None);
        await store.CompleteAsync("scope", "week", "7", CancellationToken.None);

        (await Document("week"))["ExpiresAt"].ToUniversalTime().ShouldBe(Now.AddDays(7).UtcDateTime);
    }
}
