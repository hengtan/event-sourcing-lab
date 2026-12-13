using Lab.Accounts.Application;
using Lab.Mongo;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lab.Accounts.Infrastructure;

/// <summary>
/// Export jobs in their own collection. A unique index on (TenantId, AccountId, IdempotencyKey) makes a repeated request find the job it
/// created, and the claim is a single FindOneAndUpdate, so two workers never take the same job while its lease is valid. Instants that the
/// claim compares are kept as Unix milliseconds, which order correctly whatever the serializer does with dates.
/// </summary>
public sealed class MongoStatementExportStore : IStatementExportStore
{
    private readonly IMongoCollection<ExportDocument> _jobs;

    public MongoStatementExportStore(IMongoClient client, string database)
    {
        MongoConventions.Register();
        _jobs = client.GetDatabase(database).GetCollection<ExportDocument>("statement_exports");
        _jobs.Indexes.CreateMany(
        [
            new CreateIndexModel<ExportDocument>(
                Builders<ExportDocument>.IndexKeys.Ascending(d => d.TenantId).Ascending(d => d.AccountId).Ascending(d => d.IdempotencyKey),
                new CreateIndexOptions { Name = "tenant_account_key", Unique = true }),
            new CreateIndexModel<ExportDocument>(
                Builders<ExportDocument>.IndexKeys.Ascending(d => d.Status).Ascending(d => d.LeaseUntilMs).Ascending(d => d.CreatedAtMs),
                new CreateIndexOptions { Name = "claim" }),
        ]);
    }

    public async Task<StatementExportJob> CreateOrGetAsync(StatementExportJob job, CancellationToken ct)
    {
        try
        {
            await _jobs.InsertOneAsync(ExportDocument.Of(job), cancellationToken: ct);
            return job;
        }
        catch (MongoWriteException e) when (e.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            var existing = await _jobs.Find(d => d.TenantId == job.TenantId && d.AccountId == job.AccountId && d.IdempotencyKey == job.IdempotencyKey)
                .FirstAsync(ct);
            return existing.ToJob();
        }
    }

    public async Task<StatementExportJob?> GetAsync(Guid id, CancellationToken ct)
    {
        var doc = await _jobs.Find(d => d.Id == id).FirstOrDefaultAsync(ct);
        return doc?.ToJob();
    }

    public async Task<StatementExportJob?> ClaimAsync(DateTimeOffset now, TimeSpan lease, int maxAttempts, CancellationToken ct)
    {
        var f = Builders<ExportDocument>.Filter;
        var nowMs = now.ToUnixTimeMilliseconds();
        var claimable = f.In(d => d.Status, [StatementExportStatus.Pending, StatementExportStatus.Running]) & f.Lte(d => d.LeaseUntilMs, nowMs);

        await _jobs.UpdateManyAsync(
            claimable & f.Gte(d => d.Attempts, maxAttempts),
            Builders<ExportDocument>.Update
                .Set(d => d.Status, StatementExportStatus.Failed)
                .Set(d => d.ErrorCode, StatementExportErrors.GaveUp.Code)
                .Set(d => d.ErrorMessage, StatementExportErrors.GaveUp.Message),
            cancellationToken: ct);

        var doc = await _jobs.FindOneAndUpdateAsync(
            claimable & f.Lt(d => d.Attempts, maxAttempts),
            Builders<ExportDocument>.Update
                .Set(d => d.Status, StatementExportStatus.Running)
                .Set(d => d.LeaseUntilMs, (now + lease).ToUnixTimeMilliseconds())
                .Inc(d => d.Attempts, 1),
            new FindOneAndUpdateOptions<ExportDocument>
            {
                Sort = Builders<ExportDocument>.Sort.Ascending(d => d.CreatedAtMs),
                ReturnDocument = ReturnDocument.After,
            },
            ct);
        return doc?.ToJob();
    }

    public Task ReleaseAsync(Guid id, DateTimeOffset notBefore, bool refundAttempt, CancellationToken ct)
    {
        var update = Builders<ExportDocument>.Update
            .Set(d => d.Status, StatementExportStatus.Pending)
            .Set(d => d.LeaseUntilMs, notBefore.ToUnixTimeMilliseconds());
        if (refundAttempt)
        {
            update = update.Inc(d => d.Attempts, -1);
        }

        return _jobs.UpdateOneAsync(d => d.Id == id && d.Status == StatementExportStatus.Running, update, cancellationToken: ct);
    }

    public Task CompleteAsync(Guid id, string objectKey, int rows, long bytes, DateTimeOffset readyAt, CancellationToken ct) =>
        _jobs.UpdateOneAsync(
            d => d.Id == id && d.Status != StatementExportStatus.Ready,
            Builders<ExportDocument>.Update
                .Set(d => d.Status, StatementExportStatus.Ready)
                .Set(d => d.LeaseUntilMs, 0)
                .Set(d => d.ObjectKey, objectKey)
                .Set(d => d.Rows, rows)
                .Set(d => d.Bytes, bytes)
                .Set(d => d.ReadyAtMs, readyAt.ToUnixTimeMilliseconds()),
            cancellationToken: ct);

    public Task FailAsync(Guid id, string code, string message, CancellationToken ct) =>
        _jobs.UpdateOneAsync(
            d => d.Id == id && d.Status != StatementExportStatus.Ready,
            Builders<ExportDocument>.Update
                .Set(d => d.Status, StatementExportStatus.Failed)
                .Set(d => d.LeaseUntilMs, 0)
                .Set(d => d.ErrorCode, code)
                .Set(d => d.ErrorMessage, message),
            cancellationToken: ct);

    internal sealed class ExportDocument
    {
        [BsonId]
        public Guid Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public Guid AccountId { get; set; }

        public Guid HolderId { get; set; }

        public string IdempotencyKey { get; set; } = string.Empty;

        public string Fingerprint { get; set; } = string.Empty;

        public long FromMs { get; set; }

        public long ToMs { get; set; }

        public string Format { get; set; } = string.Empty;

        public long MinRevision { get; set; }

        public long CreatedAtMs { get; set; }

        public string Status { get; set; } = StatementExportStatus.Pending;

        public int Attempts { get; set; }

        public long LeaseUntilMs { get; set; }

        public string? ObjectKey { get; set; }

        public int? Rows { get; set; }

        public long? Bytes { get; set; }

        public long? ReadyAtMs { get; set; }

        public string? ErrorCode { get; set; }

        public string? ErrorMessage { get; set; }

        public static ExportDocument Of(StatementExportJob j) => new()
        {
            Id = j.Id, TenantId = j.TenantId, AccountId = j.AccountId, HolderId = j.HolderId, IdempotencyKey = j.IdempotencyKey,
            Fingerprint = j.Fingerprint, FromMs = j.From.ToUnixTimeMilliseconds(), ToMs = j.To.ToUnixTimeMilliseconds(), Format = j.Format,
            MinRevision = j.MinRevision, CreatedAtMs = j.CreatedAt.ToUnixTimeMilliseconds(), Status = j.Status, Attempts = j.Attempts,
            LeaseUntilMs = j.LeaseUntil?.ToUnixTimeMilliseconds() ?? 0, ObjectKey = j.ObjectKey, Rows = j.Rows, Bytes = j.Bytes,
            ReadyAtMs = j.ReadyAt?.ToUnixTimeMilliseconds(), ErrorCode = j.ErrorCode, ErrorMessage = j.ErrorMessage,
        };

        public StatementExportJob ToJob() => new(
            Id, TenantId, AccountId, HolderId, IdempotencyKey, Fingerprint, DateTimeOffset.FromUnixTimeMilliseconds(FromMs),
            DateTimeOffset.FromUnixTimeMilliseconds(ToMs), Format, MinRevision, DateTimeOffset.FromUnixTimeMilliseconds(CreatedAtMs), Status, Attempts,
            LeaseUntilMs == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(LeaseUntilMs), ObjectKey, Rows, Bytes,
            ReadyAtMs is { } ready ? DateTimeOffset.FromUnixTimeMilliseconds(ready) : null, ErrorCode, ErrorMessage);
    }
}
