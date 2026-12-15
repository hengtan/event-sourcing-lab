using Lab.Projections;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lab.Mongo;

internal sealed class CheckpointDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    [BsonIgnoreIfNull]
    public long? Position { get; set; }

    public long Fence { get; set; }
}

/// <summary>
/// The shared "checkpoints" collection with a fencing token next to each position. A write that runs under <see cref="ProjectionFence"/>
/// only lands when the stored fence is not above its token, and it raises the fence to that token. The filter and the write are a single
/// upsert, so when the fence is higher the upsert tries to insert a second document with the same id and the duplicate key refuses it,
/// inside whatever transaction the caller opened. A write without a token neither checks nor moves the fence.
/// </summary>
public sealed class MongoFencedCheckpoints
{
    private readonly IMongoCollection<CheckpointDocument> _checkpoints;

    public MongoFencedCheckpoints(IMongoDatabase database)
    {
        MongoConventions.Register();
        _checkpoints = database.GetCollection<CheckpointDocument>("checkpoints");
    }

    public Task SaveAsync(IClientSessionHandle? session, string name, long position, CancellationToken ct) =>
        WriteAsync(session, name, Builders<CheckpointDocument>.Update.Set(c => c.Position, position), ct);

    /// <summary>Reads the position. Under a token it first claims the checkpoint, so a paused older leader can no longer write it afterwards.</summary>
    public async Task<long?> GetAsync(string name, CancellationToken ct)
    {
        if (ProjectionFence.Current is { } token)
        {
            return (await ClaimAsync(name, token, ct)).Position;
        }

        var doc = await _checkpoints.Find(c => c.Id == name).FirstOrDefaultAsync(ct);
        return doc?.Position;
    }

    /// <summary>
    /// Under a token, raises the fence to it or throws <see cref="FencedWriteRejectedException"/> when a newer token already holds the
    /// checkpoint. A reset calls it before it deletes any read-model document, so a stale leader is turned away before it destroys anything.
    /// Without a token it does nothing.
    /// </summary>
    public async Task ClaimAsync(string name, CancellationToken ct)
    {
        if (ProjectionFence.Current is { } token)
        {
            await ClaimAsync(name, token, ct);
        }
    }

    private Task<CheckpointDocument> ClaimAsync(string name, long token, CancellationToken ct) =>
        FencedAsync(name, token, () => _checkpoints.FindOneAndUpdateAsync(
            Fenced(name, token),
            Builders<CheckpointDocument>.Update.Set(c => c.Fence, token),
            new FindOneAndUpdateOptions<CheckpointDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After },
            ct));

    public async Task<long> FenceOfAsync(string name, CancellationToken ct)
    {
        var doc = await _checkpoints.Find(c => c.Id == name).FirstOrDefaultAsync(ct);
        return doc?.Fence ?? 0;
    }

    /// <summary>Without a token the document goes away as before. Under one the position is cleared and the fence stays, so a reset cannot reopen the door to an older leader.</summary>
    public Task ResetAsync(IClientSessionHandle? session, string name, CancellationToken ct)
    {
        if (ProjectionFence.Current is null)
        {
            return session is null
                ? _checkpoints.DeleteOneAsync(c => c.Id == name, ct)
                : _checkpoints.DeleteOneAsync(session, c => c.Id == name, cancellationToken: ct);
        }

        return WriteAsync(session, name, Builders<CheckpointDocument>.Update.Unset(c => c.Position), ct);
    }

    private Task<UpdateResult> WriteAsync(IClientSessionHandle? session, string name, UpdateDefinition<CheckpointDocument> update, CancellationToken ct)
    {
        var options = new UpdateOptions { IsUpsert = true };
        if (ProjectionFence.Current is not { } token)
        {
            return session is null
                ? _checkpoints.UpdateOneAsync(c => c.Id == name, update, options, ct)
                : _checkpoints.UpdateOneAsync(session, c => c.Id == name, update, options, ct);
        }

        var fenced = Builders<CheckpointDocument>.Update.Combine(update, Builders<CheckpointDocument>.Update.Set(c => c.Fence, token));
        return FencedAsync(name, token, () => session is null
            ? _checkpoints.UpdateOneAsync(Fenced(name, token), fenced, options, ct)
            : _checkpoints.UpdateOneAsync(session, Fenced(name, token), fenced, options, ct));
    }

    private static FilterDefinition<CheckpointDocument> Fenced(string name, long token)
    {
        var f = Builders<CheckpointDocument>.Filter;
        return f.Eq(c => c.Id, name) & (f.Lte(c => c.Fence, token) | f.Exists(c => c.Fence, false));
    }

    private static async Task<T> FencedAsync<T>(string name, long token, Func<Task<T>> write)
    {
        try
        {
            return await write();
        }
        catch (MongoWriteException e) when (e.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            throw new FencedWriteRejectedException(name, token);
        }
        catch (MongoCommandException e) when (e.Code == 11000)
        {
            throw new FencedWriteRejectedException(name, token);
        }
    }
}
