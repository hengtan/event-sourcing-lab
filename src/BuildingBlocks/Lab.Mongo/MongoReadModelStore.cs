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

internal sealed class CheckpointDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    public long Position { get; set; }
}

public sealed class MongoReadModelStore<TModel> : IReadModelStore<TModel> where TModel : class
{
    private readonly IMongoClient _client;
    private readonly IMongoCollection<Document<TModel>> _docs;
    private readonly IMongoCollection<CheckpointDocument> _checkpoints;

    public MongoReadModelStore(IMongoClient client, string database, string collection)
    {
        MongoConventions.Register();
        _client = client;
        var db = client.GetDatabase(database);
        _docs = db.GetCollection<Document<TModel>>(collection);
        _checkpoints = db.GetCollection<CheckpointDocument>("checkpoints");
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
                await SaveCheckpointAsync(s, projection, position, token);
                return true;
            },
            cancellationToken: ct);
    }

    public async Task CheckpointAsync(string projection, long position, CancellationToken ct) =>
        await SaveCheckpointAsync(null, projection, position, ct);

    public async Task<long?> GetCheckpointAsync(string projection, CancellationToken ct)
    {
        var doc = await _checkpoints.Find(c => c.Id == projection).FirstOrDefaultAsync(ct);
        return doc?.Position;
    }

    public async Task ResetAsync(string projection, CancellationToken ct)
    {
        await _docs.DeleteManyAsync(FilterDefinition<Document<TModel>>.Empty, ct);
        await _checkpoints.DeleteOneAsync(c => c.Id == projection, ct);
    }

    private async Task SaveCheckpointAsync(IClientSessionHandle? session, string projection, long position, CancellationToken ct)
    {
        var doc = new CheckpointDocument { Id = projection, Position = position };
        var options = new ReplaceOptions { IsUpsert = true };
        if (session is null)
        {
            await _checkpoints.ReplaceOneAsync(c => c.Id == projection, doc, options, ct);
        }
        else
        {
            await _checkpoints.ReplaceOneAsync(session, c => c.Id == projection, doc, options, ct);
        }
    }
}
