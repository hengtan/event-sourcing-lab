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

    /// <summary>A BSON date, set only when the result is stored, so the TTL index never removes a key in progress.</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    [BsonIgnoreIfNull]
    public DateTime? ExpiresAt { get; set; }
}

/// <summary>
/// Durable: a retry with an old key still replays the stored result after a restart. The document id is the scope and the key; the scope
/// carries the command and, for a request, the tenant and the caller. Documents written before that scoping keep their old id and are
/// only read through <see cref="FindUnscopedResultAsync"/>, which answers a request with exactly the same hash. A stored result is kept for
/// the retention (30 days by default) and then removed by a TTL index on <c>ExpiresAt</c>; a key in progress has no expiry and is never removed.
/// </summary>
public sealed class MongoIdempotencyStore : IIdempotencyStore
{
    public const string ExpiryIndexName = "ttl_expires_at";

    public static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(30);

    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(30);

    private readonly IMongoCollection<IdempotencyDocument> _collection;
    private readonly TimeProvider _time;
    private readonly TimeSpan _retention;
    private Task? _expiryIndex;

    public MongoIdempotencyStore(IMongoClient client, string database, TimeProvider time, TimeSpan? retention = null)
    {
        MongoConventions.Register();
        _time = time;
        _retention = retention ?? DefaultRetention;
        _collection = client.GetDatabase(database).GetCollection<IdempotencyDocument>("idempotency");
    }

    /// <summary>Creates the TTL index once per process, and again after a failed try. Mongo treats creating an identical index as a no-op.</summary>
    public Task EnsureExpiryIndexAsync()
    {
        var current = _expiryIndex;
        if (current is null || current.IsFaulted || current.IsCanceled)
        {
            current = _expiryIndex = _collection.Indexes.CreateOneAsync(new CreateIndexModel<IdempotencyDocument>(
                Builders<IdempotencyDocument>.IndexKeys.Ascending(d => d.ExpiresAt),
                new CreateIndexOptions { Name = ExpiryIndexName, ExpireAfter = TimeSpan.Zero }));
        }

        return current;
    }

    private static string IdOf(string scope, string key) => $"{scope}|{key}";

    public async Task<IdempotencyBegin> BeginAsync(string scope, string key, string requestHash, CancellationToken ct)
    {
        await EnsureExpiryIndexAsync();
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
        var expiresAt = (_time.GetUtcNow() + _retention).UtcDateTime;
        return _collection.UpdateOneAsync(
            d => d.Id == id,
            Builders<IdempotencyDocument>.Update.Set(d => d.Payload, payload).Set(d => d.ExpiresAt, expiresAt),
            cancellationToken: ct);
    }

    public Task AbortAsync(string scope, string key, CancellationToken ct)
    {
        var id = IdOf(scope, key);
        return _collection.DeleteOneAsync(d => d.Id == id && d.Payload == null, ct);
    }
}
