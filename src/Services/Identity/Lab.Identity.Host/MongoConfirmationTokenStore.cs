using MongoDB.Bson;
using MongoDB.Driver;

namespace Lab.Identity.Host;

public class MongoConfirmationTokenStore : IConfirmationTokenStore
{
    public const string CollectionName = "email_confirmations";

    private readonly IMongoCollection<BsonDocument> _tokens;

    public MongoConfirmationTokenStore(IMongoClient client, string database)
        : this(client, database, CollectionName)
    {
    }

    protected MongoConfirmationTokenStore(IMongoClient client, string database, string collection)
    {
        _tokens = client.GetDatabase(database).GetCollection<BsonDocument>(collection);
        _tokens.Indexes.CreateMany(
        [
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("hash"), new CreateIndexOptions { Unique = true }),
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("expiresAt"), new CreateIndexOptions { ExpireAfter = TimeSpan.Zero }),
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("customer")),
        ]);
    }

    public Task InsertAsync(ConfirmationToken token, CancellationToken ct) =>
        _tokens.InsertOneAsync(
            new BsonDocument
            {
                ["hash"] = token.Hash,
                ["customer"] = token.CustomerId.ToString("N"),
                ["issuedAt"] = token.IssuedAt.UtcDateTime,
                ["expiresAt"] = token.ExpiresAt.UtcDateTime,
                ["usedAt"] = BsonNull.Value,
            },
            cancellationToken: ct);

    public async Task<ConfirmationToken?> ConsumeAsync(string hash, DateTimeOffset now, CancellationToken ct)
    {
        var filter = Builders<BsonDocument>.Filter;
        var consumed = await _tokens.FindOneAndUpdateAsync(
            filter.And(filter.Eq("hash", hash), filter.Eq("usedAt", BsonNull.Value), filter.Gt("expiresAt", now.UtcDateTime)),
            Builders<BsonDocument>.Update.Set("usedAt", now.UtcDateTime),
            new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.Before },
            ct);
        return consumed is null ? null : From(consumed);
    }

    public Task RevokeForCustomerAsync(Guid customerId, CancellationToken ct) =>
        _tokens.DeleteManyAsync(Builders<BsonDocument>.Filter.Eq("customer", customerId.ToString("N")), ct);

    private static ConfirmationToken From(BsonDocument doc) => new(
        doc["hash"].AsString,
        Guid.ParseExact(doc["customer"].AsString, "N"),
        new DateTimeOffset(doc["issuedAt"].ToUniversalTime(), TimeSpan.Zero),
        new DateTimeOffset(doc["expiresAt"].ToUniversalTime(), TimeSpan.Zero),
        doc["usedAt"].IsBsonNull ? null : new DateTimeOffset(doc["usedAt"].ToUniversalTime(), TimeSpan.Zero));
}

public sealed class MongoPasswordResetTokenStore(IMongoClient client, string database)
    : MongoConfirmationTokenStore(client, database, ResetCollectionName), IPasswordResetTokenStore
{
    public const string ResetCollectionName = "password_resets";
}
