using MongoDB.Bson;
using MongoDB.Driver;

namespace Lab.Identity.Host;

public sealed class MongoIssuedAccessTokenStore : IIssuedAccessTokenStore
{
    public const string CollectionName = "issued_access_tokens";

    private readonly IMongoCollection<BsonDocument> _tokens;

    public MongoIssuedAccessTokenStore(IMongoClient client, string database)
    {
        _tokens = client.GetDatabase(database).GetCollection<BsonDocument>(CollectionName);
        _tokens.Indexes.CreateMany(
        [
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("expiresAt"), new CreateIndexOptions { ExpireAfter = TimeSpan.Zero }),
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("customer")),
        ]);
    }

    public Task RecordAsync(IssuedAccessToken token, CancellationToken ct) =>
        _tokens.ReplaceOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", token.TokenId),
            new BsonDocument
            {
                ["_id"] = token.TokenId,
                ["customer"] = token.CustomerId.ToString("N"),
                ["expiresAt"] = token.ExpiresAt.UtcDateTime,
            },
            new ReplaceOptions { IsUpsert = true },
            ct);

    public async Task<IReadOnlyList<IssuedAccessToken>> LiveForAsync(Guid customerId, DateTimeOffset now, CancellationToken ct)
    {
        var filter = Builders<BsonDocument>.Filter;
        var docs = await _tokens.Find(filter.And(filter.Eq("customer", customerId.ToString("N")), filter.Gt("expiresAt", now.UtcDateTime))).ToListAsync(ct);
        return [.. docs.Select(d => new IssuedAccessToken(d["_id"].AsString, customerId, new DateTimeOffset(d["expiresAt"].ToUniversalTime(), TimeSpan.Zero)))];
    }
}
