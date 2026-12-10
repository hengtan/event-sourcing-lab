using Lab.Auth;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lab.Auth.Mongo;

public sealed class MongoTokenRevocationStore : ITokenRevocationStore
{
    public const string CollectionName = "revoked_tokens";
    public const string ExpiresField = "expiresAt";

    private readonly IMongoCollection<BsonDocument> _revoked;
    private readonly TimeProvider _time;

    public MongoTokenRevocationStore(IMongoClient client, string database, TimeProvider time)
    {
        _time = time;
        _revoked = client.GetDatabase(database).GetCollection<BsonDocument>(CollectionName);
        _revoked.Indexes.CreateOne(new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending(ExpiresField), new CreateIndexOptions { ExpireAfter = TimeSpan.Zero }));
    }

    public Task RevokeAsync(string tokenId, DateTimeOffset expiresAt, CancellationToken ct) =>
        _revoked.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", tokenId),
            new BsonDocument { ["_id"] = tokenId, [ExpiresField] = expiresAt.UtcDateTime },
            new ReplaceOptions { IsUpsert = true },
            ct);

    public async Task<bool> IsRevokedAsync(string tokenId, CancellationToken ct)
    {
        var filter = Builders<BsonDocument>.Filter.And(
            Builders<BsonDocument>.Filter.Eq("_id", tokenId),
            Builders<BsonDocument>.Filter.Gt(ExpiresField, _time.GetUtcNow().UtcDateTime));
        return await _revoked.Find(filter).Limit(1).AnyAsync(ct);
    }
}
