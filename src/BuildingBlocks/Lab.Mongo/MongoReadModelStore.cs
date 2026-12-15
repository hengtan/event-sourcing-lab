using Lab.Projections;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lab.Mongo;

internal sealed class Document<TModel>
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    public TModel Model { get; set; } = default!;
}

public sealed class MongoReadModelStore<TModel> : IReadModelStore<TModel> where TModel : class
{
    private readonly IMongoClient _client;
    private readonly IMongoCollection<Document<TModel>> _docs;
    private readonly MongoFencedCheckpoints _checkpoints;

    public MongoReadModelStore(IMongoClient client, string database, string collection)
    {
        MongoConventions.Register();
        _client = client;
        var db = client.GetDatabase(database);
        _docs = db.GetCollection<Document<TModel>>(collection);
        _checkpoints = new MongoFencedCheckpoints(db);
    }

    public async Task<TModel?> GetAsync(string id, CancellationToken ct)
    {
        var doc = await _docs.Find(d => d.Id == id).FirstOrDefaultAsync(ct);
        return doc is null ? null : doc.Model;
    }

    public async Task<IReadOnlyList<TModel>> ListAsync(string idPrefix, CancellationToken ct)
    {
        var filter = Builders<Document<TModel>>.Filter.Regex(d => d.Id, new MongoDB.Bson.BsonRegularExpression("^" + System.Text.RegularExpressions.Regex.Escape(idPrefix)));
        var docs = await _docs.Find(filter).ToListAsync(ct);
        return [.. docs.Select(d => d.Model)];
    }

    public async Task ApplyAsync(string projection, long position, string id, Func<TModel?, TModel> fold, CancellationToken ct)
    {
        using var session = await _client.StartSessionAsync(cancellationToken: ct);
        await session.WithTransactionAsync(
            async (s, token) =>
            {
                var existing = await _docs.Find(s, d => d.Id == id).FirstOrDefaultAsync(token);
                var next = fold(existing is null ? null : existing.Model);

                await _docs.ReplaceOneAsync(
                    s, d => d.Id == id, new Document<TModel> { Id = id, Model = next }, new ReplaceOptions { IsUpsert = true }, token);
                await _checkpoints.SaveAsync(s, projection, position, token);
                return true;
            },
            cancellationToken: ct);
    }

    public Task CheckpointAsync(string projection, long position, CancellationToken ct) =>
        _checkpoints.SaveAsync(null, projection, position, ct);

    public Task<long?> GetCheckpointAsync(string projection, CancellationToken ct) => _checkpoints.GetAsync(projection, ct);

    public async Task ResetAsync(string projection, CancellationToken ct)
    {
        await _checkpoints.ClaimAsync(projection, ct);
        await _docs.DeleteManyAsync(FilterDefinition<Document<TModel>>.Empty, ct);
        await _checkpoints.ResetAsync(null, projection, ct);
    }
}
