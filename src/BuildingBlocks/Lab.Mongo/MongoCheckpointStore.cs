using Lab.Projections;
using MongoDB.Driver;

namespace Lab.Mongo;

/// <summary>Same collection and document shape the read-model store uses, so the two can coexist.</summary>
public sealed class MongoCheckpointStore(IMongoClient client, string database) : ICheckpointStore
{
    private readonly IMongoCollection<CheckpointDocument> _checkpoints =
        client.GetDatabase(database).GetCollection<CheckpointDocument>("checkpoints");

    public async Task<long?> GetAsync(string name, CancellationToken ct)
    {
        var doc = await _checkpoints.Find(c => c.Id == name).FirstOrDefaultAsync(ct);
        return doc?.Position;
    }

    public Task SaveAsync(string name, long position, CancellationToken ct) =>
        _checkpoints.ReplaceOneAsync(
            c => c.Id == name, new CheckpointDocument { Id = name, Position = position }, new ReplaceOptions { IsUpsert = true }, ct);

    public Task ResetAsync(string name, CancellationToken ct) => _checkpoints.DeleteOneAsync(c => c.Id == name, ct);
}
