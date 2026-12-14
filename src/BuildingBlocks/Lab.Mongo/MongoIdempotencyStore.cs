using Lab.Application;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lab.Mongo;

internal sealed class IdempotencyDocument
{
    [BsonId]
    public string Id { get; set; } = string.Empty;

    public string Hash { get; set; } = string.Empty;

    public string? Payload { get; set; }

    public DateTimeOffset StartedAt { get; set; }
}

/// <summary>
/// Durable: a retry with an old key still replays the stored result after a restart. The document id is the scope and the key; the scope
/// carries the command and, for a request, the tenant and the caller. Documents written before that scoping keep their old id and are
/// only read through <see cref="FindUnscopedResultAsync"/>, which answers a request with exactly the same hash.
/// </summary>
public sealed class MongoIdempotencyStore : IIdempotencyStore
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(30);

    private readonly IMongoCollection<IdempotencyDocument> _collection;
    private readonly TimeProvider _time;

    public MongoIdempotencyStore(IMongoClient client, string database, TimeProvider time)
    {
        MongoConventions.Register();
        _time = time;
        _collection = client.GetDatabase(database).GetCollection<IdempotencyDocument>("idempotency");
    }

    private static string IdOf(string scope, string key) => $"{scope}|{key}";

    public async Task<IdempotencyBegin> BeginAsync(string scope, string key, string requestHash, CancellationToken ct)
    {
        var id = IdOf(scope, key);
        var now = _time.GetUtcNow();

        try
        {
            await _collection.InsertOneAsync(new IdempotencyDocument { Id = id, Hash = requestHash, StartedAt = now }, cancellationToken: ct);
            return new IdempotencyBegin(IdempotencyState.Started);
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            var existing = await _collection.Find(d => d.Id == id).FirstOrDefaultAsync(ct);
            if (existing is null)
            {
                return new IdempotencyBegin(IdempotencyState.InProgress, RetryAfter: TimeSpan.FromSeconds(1));
            }

            if (existing.Hash != requestHash)
            {
                return new IdempotencyBegin(IdempotencyState.PayloadMismatch);
            }

            if (existing.Payload is not null)
            {
                return new IdempotencyBegin(IdempotencyState.Completed, existing.Payload);
            }

            if (now - existing.StartedAt < StaleAfter)
            {
                return new IdempotencyBegin(IdempotencyState.InProgress, RetryAfter: StaleAfter - (now - existing.StartedAt));
            }

            var taken = await _collection.ReplaceOneAsync(
                d => d.Id == id && d.StartedAt == existing.StartedAt && d.Payload == null,
                new IdempotencyDocument { Id = id, Hash = requestHash, StartedAt = now },
                cancellationToken: ct);

            return taken.ModifiedCount == 1
                ? new IdempotencyBegin(IdempotencyState.Started)
                : new IdempotencyBegin(IdempotencyState.InProgress, RetryAfter: StaleAfter);
        }
    }

    public async Task<string?> FindUnscopedResultAsync(string scope, string key, string requestHash, CancellationToken ct)
    {
        var id = IdOf(scope, key);
        var stored = await _collection.Find(d => d.Id == id && d.Hash == requestHash && d.Payload != null).FirstOrDefaultAsync(ct);
        return stored?.Payload;
    }

    public Task CompleteAsync(string scope, string key, string payload, CancellationToken ct)
    {
        var id = IdOf(scope, key);
        return _collection.UpdateOneAsync(d => d.Id == id, Builders<IdempotencyDocument>.Update.Set(d => d.Payload, payload), cancellationToken: ct);
    }

    public Task AbortAsync(string scope, string key, CancellationToken ct)
    {
        var id = IdOf(scope, key);
        return _collection.DeleteOneAsync(d => d.Id == id && d.Payload == null, ct);
    }
}
