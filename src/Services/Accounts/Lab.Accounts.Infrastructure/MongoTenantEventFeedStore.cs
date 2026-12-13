using Lab.Accounts.Application;
using Lab.Mongo;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lab.Accounts.Infrastructure;

/// <summary>
/// The feed lives in its own collection with a compound index on (TenantId, Position), so a page costs one index range scan
/// over the caller's tenant only, however much traffic the other tenants produce. The account map and the checkpoint commit
/// in the same transaction as the entry.
/// </summary>
public sealed class MongoTenantEventFeedStore : ITenantEventFeedStore
{
    private readonly IMongoClient _client;
    private readonly IMongoCollection<FeedDocument> _feed;
    private readonly IMongoCollection<FeedAccountDocument> _accounts;
    private readonly IMongoCollection<FeedCheckpointDocument> _checkpoints;

    public MongoTenantEventFeedStore(IMongoClient client, string database)
    {
        MongoConventions.Register();
        _client = client;
        var db = client.GetDatabase(database);
        _feed = db.GetCollection<FeedDocument>("event_feed");
        _accounts = db.GetCollection<FeedAccountDocument>("event_feed_accounts");
        _checkpoints = db.GetCollection<FeedCheckpointDocument>("checkpoints");
        _feed.Indexes.CreateOne(new CreateIndexModel<FeedDocument>(
            Builders<FeedDocument>.IndexKeys.Ascending(d => d.TenantId).Ascending(d => d.Position),
            new CreateIndexOptions { Name = "tenant_position", Unique = true }));
    }

    public async Task<string?> TenantOfAsync(string accountId, CancellationToken ct)
    {
        var doc = await _accounts.Find(a => a.Id == accountId).FirstOrDefaultAsync(ct);
        return doc?.TenantId;
    }

    public async Task AppendAsync(string projection, long position, FeedAccount? opened, FeedEntry? entry, CancellationToken ct)
    {
        using var session = await _client.StartSessionAsync(cancellationToken: ct);
        await session.WithTransactionAsync(
            async (s, token) =>
            {
                var upsert = new ReplaceOptions { IsUpsert = true };
                if (opened is not null)
                {
                    await _accounts.ReplaceOneAsync(
                        s, a => a.Id == opened.Id, new FeedAccountDocument { Id = opened.Id, TenantId = opened.TenantId }, upsert, token);
                }

                if (entry is not null)
                {
                    await _feed.ReplaceOneAsync(
                        s, d => d.Id == entry.Id,
                        new FeedDocument { Id = entry.Id, TenantId = entry.TenantId, Position = entry.Position, Payload = entry.Payload }, upsert, token);
                }

                await _checkpoints.ReplaceOneAsync(
                    s, c => c.Id == projection, new FeedCheckpointDocument { Id = projection, Position = position }, upsert, token);
                return true;
            },
            cancellationToken: ct);
    }

    public async Task<IReadOnlyList<FeedEntry>> ReadAsync(string tenantId, long? afterPosition, int take, CancellationToken ct)
    {
        var filter = Builders<FeedDocument>.Filter.Eq(d => d.TenantId, tenantId);
        if (afterPosition is { } after)
        {
            filter &= Builders<FeedDocument>.Filter.Gt(d => d.Position, after);
        }

        var docs = await _feed.Find(filter).SortBy(d => d.Position).Limit(take).ToListAsync(ct);
        return [.. docs.Select(d => new FeedEntry(d.Id, d.TenantId, d.Position, d.Payload))];
    }

    public async Task<long?> GetCheckpointAsync(string projection, CancellationToken ct)
    {
        var doc = await _checkpoints.Find(c => c.Id == projection).FirstOrDefaultAsync(ct);
        return doc?.Position;
    }

    public async Task ResetAsync(string projection, CancellationToken ct)
    {
        await _feed.DeleteManyAsync(FilterDefinition<FeedDocument>.Empty, ct);
        await _accounts.DeleteManyAsync(FilterDefinition<FeedAccountDocument>.Empty, ct);
        await _checkpoints.DeleteOneAsync(c => c.Id == projection, ct);
    }

    internal sealed class FeedDocument
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;

        public string TenantId { get; set; } = string.Empty;

        public long Position { get; set; }

        public string Payload { get; set; } = string.Empty;
    }

    internal sealed class FeedAccountDocument
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;

        public string TenantId { get; set; } = string.Empty;
    }

    internal sealed class FeedCheckpointDocument
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;

        public long Position { get; set; }
    }
}
