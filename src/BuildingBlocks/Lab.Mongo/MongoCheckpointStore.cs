using Lab.Projections;
using MongoDB.Driver;

namespace Lab.Mongo;

/// <summary>Same collection and document shape the read-model store uses, fence included, so the two can coexist.</summary>
public sealed class MongoCheckpointStore(IMongoClient client, string database) : ICheckpointStore
{
    private readonly MongoFencedCheckpoints _checkpoints = new(client.GetDatabase(database));

    public Task<long?> GetAsync(string name, CancellationToken ct) => _checkpoints.GetAsync(name, ct);

    public Task SaveAsync(string name, long position, CancellationToken ct) => _checkpoints.SaveAsync(null, name, position, ct);

    public Task ResetAsync(string name, CancellationToken ct) => _checkpoints.ResetAsync(null, name, ct);
}
