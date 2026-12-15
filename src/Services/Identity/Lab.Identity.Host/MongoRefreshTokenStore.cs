using MongoDB.Bson;
using MongoDB.Driver;

namespace Lab.Identity.Host;

public sealed class MongoRefreshTokenStore : IRefreshTokenStore
{
    public const string CollectionName = "refresh_tokens";

    private readonly IMongoCollection<BsonDocument> _tokens;

    public MongoRefreshTokenStore(IMongoClient client, string database)
    {
        _tokens = client.GetDatabase(database).GetCollection<BsonDocument>(CollectionName);
        _tokens.Indexes.CreateMany(
        [
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("hash"), new CreateIndexOptions { Unique = true }),
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("expiresAt"), new CreateIndexOptions { ExpireAfter = TimeSpan.Zero }),
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("family")),
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("customer")),
        ]);
    }

    public Task InsertAsync(RefreshToken token, CancellationToken ct) =>
        _tokens.InsertOneAsync(
            new BsonDocument
            {
                ["hash"] = token.Hash,
                ["family"] = token.FamilyId.ToString("N"),
                ["customer"] = token.CustomerId.ToString("N"),
                ["tenant"] = token.TenantId,
                ["issuedAt"] = token.IssuedAt.UtcDateTime,
                ["expiresAt"] = token.ExpiresAt.UtcDateTime,
                ["usedAt"] = BsonNull.Value,
                ["replacedBy"] = BsonNull.Value,
            },
            cancellationToken: ct);

    public async Task<RefreshConsumption> ConsumeAsync(string hash, string replacedBy, DateTimeOffset now, CancellationToken ct)
    {
        var filter = Builders<BsonDocument>.Filter;
        var consumed = await _tokens.FindOneAndUpdateAsync(
            filter.And(filter.Eq("hash", hash), filter.Eq("usedAt", BsonNull.Value), filter.Gt("expiresAt", now.UtcDateTime)),
            Builders<BsonDocument>.Update.Set("usedAt", now.UtcDateTime).Set("replacedBy", replacedBy),
            new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.Before },
            ct);
        if (consumed is not null)
        {
            return new RefreshConsumption(RefreshOutcome.Rotated, From(consumed));
        }

        var existing = await FindAsync(hash, ct);
        return existing is { UsedAt: not null } && existing.ExpiresAt > now
            ? new RefreshConsumption(RefreshOutcome.Reused, existing)
            : new RefreshConsumption(RefreshOutcome.Rejected, null);
    }

    public async Task<RefreshToken?> FindAsync(string hash, CancellationToken ct) =>
        await _tokens.Find(Builders<BsonDocument>.Filter.Eq("hash", hash)).FirstOrDefaultAsync(ct) is { } doc ? From(doc) : null;

    public Task RevokeFamilyAsync(Guid familyId, CancellationToken ct) =>
        _tokens.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("family", familyId.ToString("N")), ct);

    public Task RevokeForCustomerAsync(Guid customerId, CancellationToken ct) =>
        _tokens.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("customer", customerId.ToString("N")), ct);

    private static RefreshToken From(BsonDocument doc) => new(
        doc["hash"].AsString,
        Guid.ParseExact(doc["family"].AsString, "N"),
        Guid.ParseExact(doc["customer"].AsString, "N"),
        doc["tenant"].AsString,
        new DateTimeOffset(doc["issuedAt"].ToUniversalTime(), TimeSpan.Zero),
        new DateTimeOffset(doc["expiresAt"].ToUniversalTime(), TimeSpan.Zero),
        doc["usedAt"].IsBsonNull ? null : new DateTimeOffset(doc["usedAt"].ToUniversalTime(), TimeSpan.Zero),
        doc["replacedBy"].IsBsonNull ? null : doc["replacedBy"].AsString);
}
