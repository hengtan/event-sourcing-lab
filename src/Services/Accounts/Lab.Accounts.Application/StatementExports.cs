using System.Diagnostics;
using Lab.Projections;
using Lab.SharedKernel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Accounts.Application;

public static class StatementExportStatus
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Ready = "ready";
    public const string Failed = "failed";
    public const string Expired = "expired";
}

/// <summary>
/// A statement export job, persisted before the request is answered so it survives a restart. <see cref="LeaseUntil"/> is the lease of the
/// worker that holds a running job, and the earliest time a pending job may be picked up again. <see cref="MinRevision"/> is the version of
/// the account when the export was asked for: the file is built only once the statement projection has reached it.
/// </summary>
public sealed record StatementExportJob(
    Guid Id,
    string TenantId,
    Guid AccountId,
    Guid HolderId,
    string IdempotencyKey,
    string Fingerprint,
    DateTimeOffset From,
    DateTimeOffset To,
    string Format,
    long MinRevision,
    DateTimeOffset CreatedAt,
    string Status = StatementExportStatus.Pending,
    int Attempts = 0,
    DateTimeOffset? LeaseUntil = null,
    string? ObjectKey = null,
    int? Rows = null,
    long? Bytes = null,
    DateTimeOffset? ReadyAt = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public interface IStatementExportStore
{
    /// <summary>Stores the job, or returns the one already stored for the same tenant, account and Idempotency-Key.</summary>
    Task<StatementExportJob> CreateOrGetAsync(StatementExportJob job, CancellationToken ct);

    Task<StatementExportJob?> GetAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Atomically takes the oldest job that is pending, or running with an expired lease (its worker died), marks it running with a new
    /// lease and counts the attempt. A job that has used every attempt is failed instead of taken.
    /// </summary>
    Task<StatementExportJob?> ClaimAsync(DateTimeOffset now, TimeSpan lease, int maxAttempts, CancellationToken ct);

    /// <summary>
    /// Gives a running job back, to be taken again no earlier than <paramref name="notBefore"/>. With <paramref name="refundAttempt"/> the
    /// attempt does not count, which is right when the job only waited for the projection and nothing failed.
    /// </summary>
    Task ReleaseAsync(Guid id, DateTimeOffset notBefore, bool refundAttempt, CancellationToken ct);

    Task CompleteAsync(Guid id, string objectKey, int rows, long bytes, DateTimeOffset readyAt, CancellationToken ct);

    Task FailAsync(Guid id, string code, string message, CancellationToken ct);
}

/// <summary>Where the finished files live: an S3-compatible bucket in the real stack.</summary>
public interface IExportObjectStore
{
    bool Available { get; }

    /// <summary>Creates the bucket when missing and sets its lifecycle rule, so every object expires after the retention.</summary>
    Task PrepareAsync(int retentionDays, CancellationToken ct);

    /// <summary>Writes the object. Writing the same key again replaces it, which is what makes a retried job safe.</summary>
    Task PutAsync(string key, byte[] content, string contentType, CancellationToken ct);

    Uri PresignGet(string key, string fileName, TimeSpan ttl);
}

public sealed class UnavailableExportObjectStore : IExportObjectStore
{
    public bool Available => false;

    public Task PrepareAsync(int retentionDays, CancellationToken ct) => Task.CompletedTask;

    public Task PutAsync(string key, byte[] content, string contentType, CancellationToken ct) =>
        throw new InvalidOperationException("No object store is configured.");

    public Uri PresignGet(string key, string fileName, TimeSpan ttl) =>
        throw new InvalidOperationException("No object store is configured.");
}

public sealed record StatementExportOptions(
    int MaxRows,
    long MaxBytes,
    int MaxRangeDays,
    TimeSpan UrlTtl,
    int RetentionDays,
    TimeSpan Lease,
    int MaxAttempts,
    TimeSpan PollInterval,
    TimeSpan ProjectionRetry,
    TimeSpan ProjectionWait,
    bool WorkerEnabled)
{
    public static StatementExportOptions Default { get; } = new(
        MaxRows: 10_000,
        MaxBytes: 5 * 1024 * 1024,
        MaxRangeDays: 366,
        UrlTtl: TimeSpan.FromMinutes(5),
        RetentionDays: 7,
        Lease: TimeSpan.FromMinutes(2),
        MaxAttempts: 5,
        PollInterval: TimeSpan.FromSeconds(1),
        ProjectionRetry: TimeSpan.FromMilliseconds(500),
        ProjectionWait: TimeSpan.FromMinutes(5),
        WorkerEnabled: true);
}

public sealed record StatementExportRequest(
    Guid AccountId, string TenantId, Guid HolderId, long AccountVersion, string IdempotencyKey, DateTimeOffset From, DateTimeOffset To, string? Format);

public sealed record StatementExportView(StatementExportJob Job, string Status, Uri? DownloadUrl, DateTimeOffset? DownloadExpiresAt, DateTimeOffset? ExpiresAt);

public static class StatementExportErrors
{
    public static readonly Error Unavailable = Error.Unavailable("export.unavailable", "Statement exports need an object store, and none is configured.");
    public static readonly Error UnsupportedFormat = Error.Validation("export.unsupported_format", "The only export format is csv.");
    public static readonly Error InvalidRange = Error.Validation("export.invalid_range", "from must be earlier than to.");
    public static readonly Error KeyReused = Error.Conflict("export.idempotency_key_reused", "This Idempotency-Key already asked for an export with another range or format.");

    public static Error RangeTooLong(int days) => Error.Validation("export.range_too_long", $"An export covers at most {days} days.");

    public static Error TooManyRows(int rows, int max) =>
        Error.BusinessRule("export.too_many_rows", $"The range holds {rows} statement lines and an export allows at most {max}. Ask for a shorter range.");

    public static Error TooLarge(long bytes, long max) =>
        Error.BusinessRule("export.too_large", $"The file would be {bytes} bytes and an export allows at most {max}. Ask for a shorter range.");

    public static readonly Error ProjectionBehind = Error.Failure("export.projection_behind", "The statement did not reach the version of the account in time.");

    public static readonly Error GaveUp = Error.Failure("export.gave_up", "The export failed on every attempt.");
}

/// <summary>
/// Asks for exports and answers their status. The file itself is built later by <see cref="StatementExportProcessor"/>. The row limit is
/// checked here against the statement read at the account's current version (read-your-writes, bounded wait), so a caller who just wrote
/// gets the refusal at once; the worker checks again, because the bounded wait can run out.
/// </summary>
public sealed class StatementExports(
    IStatementExportStore store, FreshReads statements, IExportObjectStore objects, StatementExportOptions options, TimeProvider clock)
{
    public bool Available => objects.Available;

    public async Task<Result<StatementExportJob>> RequestAsync(StatementExportRequest r, CancellationToken ct)
    {
        if (!objects.Available)
        {
            return StatementExportErrors.Unavailable;
        }

        var format = (r.Format ?? "csv").Trim().ToLowerInvariant();
        if (format != "csv")
        {
            return StatementExportErrors.UnsupportedFormat;
        }

        if (r.From >= r.To)
        {
            return StatementExportErrors.InvalidRange;
        }

        if (r.To - r.From > TimeSpan.FromDays(options.MaxRangeDays))
        {
            return StatementExportErrors.RangeTooLong(options.MaxRangeDays);
        }

        var now = Millis(clock.GetUtcNow());
        var from = Millis(r.From);
        var until = Millis(r.To < now ? r.To : now);
        var model = (await statements.WaitForAsync(r.AccountId, r.AccountVersion, ct)).Model;
        var rows = model is null ? 0 : StatementCsv.InRange(model, from, until).Count();
        if (rows > options.MaxRows)
        {
            return StatementExportErrors.TooManyRows(rows, options.MaxRows);
        }

        var fingerprint = $"{r.From.UtcDateTime:O}|{r.To.UtcDateTime:O}|{format}";
        var job = await store.CreateOrGetAsync(
            new StatementExportJob(Guid.NewGuid(), r.TenantId, r.AccountId, r.HolderId, r.IdempotencyKey, fingerprint, from, until, format, r.AccountVersion, now),
            ct);
        return job.Fingerprint == fingerprint ? job : StatementExportErrors.KeyReused;
    }

    public async Task<StatementExportView?> GetAsync(Guid id, CancellationToken ct)
    {
        var job = await store.GetAsync(id, ct);
        if (job is null)
        {
            return null;
        }

        if (job.Status != StatementExportStatus.Ready || job.ReadyAt is not { } readyAt || job.ObjectKey is null)
        {
            return new StatementExportView(job, job.Status, null, null, null);
        }

        var now = clock.GetUtcNow();
        var expiresAt = readyAt.AddDays(options.RetentionDays);
        if (now >= expiresAt || !objects.Available)
        {
            return new StatementExportView(job, StatementExportStatus.Expired, null, null, expiresAt);
        }

        var ttl = expiresAt - now < options.UrlTtl ? expiresAt - now : options.UrlTtl;
        var url = objects.PresignGet(job.ObjectKey, FileName(job), ttl);
        return new StatementExportView(job, StatementExportStatus.Ready, url, now + ttl, expiresAt);
    }

    private static DateTimeOffset Millis(DateTimeOffset at) => DateTimeOffset.FromUnixTimeMilliseconds(at.ToUnixTimeMilliseconds());

    public static string ObjectKeyOf(StatementExportJob job) => $"statement-exports/{job.TenantId}/{job.AccountId}/{job.Id}.{job.Format}";

    public static string FileName(StatementExportJob job) =>
        $"statement-{job.AccountId}-{job.From.UtcDateTime:yyyyMMdd}-{job.To.UtcDateTime:yyyyMMdd}.{job.Format}";
}

public enum ExportOutcome
{
    Idle,
    Completed,
    Released,
    Failed,
}

/// <summary>
/// Takes one job and turns it into a file. Every step can run twice: the object key is fixed by the job id, so a retry after a crash
/// overwrites the same object, and the range end was fixed when the job was created, so the retry writes the same lines.
/// </summary>
public sealed class StatementExportProcessor(
    IStatementExportStore store, IReadModelStore<AccountReadModel> statements, IExportObjectStore objects, StatementExportOptions options,
    TimeProvider clock, ILogger<StatementExportProcessor> logger)
{
    public async Task<ExportOutcome> RunOnceAsync(CancellationToken ct)
    {
        var job = await store.ClaimAsync(clock.GetUtcNow(), options.Lease, options.MaxAttempts, ct);
        if (job is null)
        {
            return ExportOutcome.Idle;
        }

        using var activity = LabTelemetry.Source.StartActivity("statement-export", ActivityKind.Internal);
        activity?.SetTag("export.id", job.Id.ToString());
        activity?.SetTag("export.attempt", job.Attempts);
        try
        {
            var model = await statements.GetAsync(job.AccountId.ToString(), ct);
            if (model is null || model.Version < job.MinRevision)
            {
                if (clock.GetUtcNow() - job.CreatedAt > options.ProjectionWait)
                {
                    await store.FailAsync(job.Id, StatementExportErrors.ProjectionBehind.Code, StatementExportErrors.ProjectionBehind.Message, ct);
                    return ExportOutcome.Failed;
                }

                await store.ReleaseAsync(job.Id, clock.GetUtcNow() + options.ProjectionRetry, refundAttempt: true, ct);
                return ExportOutcome.Released;
            }

            var file = StatementCsv.Build(model, job.From, job.To);
            var refused = file.Rows > options.MaxRows ? StatementExportErrors.TooManyRows(file.Rows, options.MaxRows)
                : file.Content.LongLength > options.MaxBytes ? StatementExportErrors.TooLarge(file.Content.LongLength, options.MaxBytes)
                : null;
            if (refused is not null)
            {
                await store.FailAsync(job.Id, refused.Code, refused.Message, ct);
                return ExportOutcome.Failed;
            }

            var key = StatementExports.ObjectKeyOf(job);
            await objects.PutAsync(key, file.Content, "text/csv; charset=utf-8", ct);
            await store.CompleteAsync(job.Id, key, file.Rows, file.Content.LongLength, clock.GetUtcNow(), ct);
            return ExportOutcome.Completed;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "Statement export {ExportId} attempt {Attempt} failed", job.Id, job.Attempts);
            if (job.Attempts >= options.MaxAttempts)
            {
                await store.FailAsync(job.Id, StatementExportErrors.GaveUp.Code, StatementExportErrors.GaveUp.Message, CancellationToken.None);
                return ExportOutcome.Failed;
            }

            await store.ReleaseAsync(job.Id, clock.GetUtcNow() + options.PollInterval * job.Attempts, refundAttempt: false, CancellationToken.None);
            return ExportOutcome.Released;
        }
    }
}

/// <summary>With leader election on, only the replica that holds the exports lease claims and runs jobs; the others stand by.</summary>
public sealed class StatementExportWorker(
    StatementExportProcessor processor, IExportObjectStore objects, StatementExportOptions options, ILogger<StatementExportWorker> logger,
    LeaderElection? election = null) : BackgroundService
{
    public const string Role = "statement-exports";

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        !options.WorkerEnabled || !objects.Available
            ? Task.CompletedTask
            : (election ?? LeaderElection.Off).RunAsLeaderAsync(Role, (_, ct) => WorkAsync(ct), stoppingToken);

    private async Task WorkAsync(CancellationToken stoppingToken)
    {

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await objects.PrepareAsync(options.RetentionDays, stoppingToken);
                break;
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(e, "The export bucket is not ready yet");
                await Task.Delay(options.PollInterval * 5, stoppingToken);
            }
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            ExportOutcome outcome;
            try
            {
                outcome = await processor.RunOnceAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(e, "The export worker could not reach its store");
                outcome = ExportOutcome.Idle;
            }

            if (outcome is ExportOutcome.Idle or ExportOutcome.Released)
            {
                await Task.Delay(outcome == ExportOutcome.Idle ? options.PollInterval : options.ProjectionRetry, stoppingToken);
            }
        }
    }
}

public sealed class InMemoryStatementExportStore : IStatementExportStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, StatementExportJob> _jobs = [];

    public Task<StatementExportJob> CreateOrGetAsync(StatementExportJob job, CancellationToken ct)
    {
        lock (_gate)
        {
            var existing = _jobs.Values.FirstOrDefault(j =>
                j.TenantId == job.TenantId && j.AccountId == job.AccountId && j.IdempotencyKey == job.IdempotencyKey);
            if (existing is not null)
            {
                return Task.FromResult(existing);
            }

            _jobs[job.Id] = job;
            return Task.FromResult(job);
        }
    }

    public Task<StatementExportJob?> GetAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_jobs.GetValueOrDefault(id));
        }
    }

    public Task<StatementExportJob?> ClaimAsync(DateTimeOffset now, TimeSpan lease, int maxAttempts, CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var spent in _jobs.Values.Where(j => Claimable(j, now) && j.Attempts >= maxAttempts).ToList())
            {
                _jobs[spent.Id] = spent with
                {
                    Status = StatementExportStatus.Failed, LeaseUntil = null,
                    ErrorCode = StatementExportErrors.GaveUp.Code, ErrorMessage = StatementExportErrors.GaveUp.Message,
                };
            }

            var next = _jobs.Values.Where(j => Claimable(j, now)).OrderBy(j => j.CreatedAt).FirstOrDefault();
            if (next is null)
            {
                return Task.FromResult<StatementExportJob?>(null);
            }

            var claimed = next with { Status = StatementExportStatus.Running, LeaseUntil = now + lease, Attempts = next.Attempts + 1 };
            _jobs[claimed.Id] = claimed;
            return Task.FromResult<StatementExportJob?>(claimed);
        }
    }

    public Task ReleaseAsync(Guid id, DateTimeOffset notBefore, bool refundAttempt, CancellationToken ct) =>
        Update(id, j => j.Status == StatementExportStatus.Running
            ? j with { Status = StatementExportStatus.Pending, LeaseUntil = notBefore, Attempts = refundAttempt ? Math.Max(0, j.Attempts - 1) : j.Attempts }
            : j);

    public Task CompleteAsync(Guid id, string objectKey, int rows, long bytes, DateTimeOffset readyAt, CancellationToken ct) =>
        Update(id, j => j.Status == StatementExportStatus.Ready
            ? j
            : j with { Status = StatementExportStatus.Ready, LeaseUntil = null, ObjectKey = objectKey, Rows = rows, Bytes = bytes, ReadyAt = readyAt });

    public Task FailAsync(Guid id, string code, string message, CancellationToken ct) =>
        Update(id, j => j.Status == StatementExportStatus.Ready
            ? j
            : j with { Status = StatementExportStatus.Failed, LeaseUntil = null, ErrorCode = code, ErrorMessage = message });

    private static bool Claimable(StatementExportJob j, DateTimeOffset now) =>
        (j.Status == StatementExportStatus.Pending || j.Status == StatementExportStatus.Running) && (j.LeaseUntil is null || j.LeaseUntil <= now);

    private Task Update(Guid id, Func<StatementExportJob, StatementExportJob> change)
    {
        lock (_gate)
        {
            if (_jobs.TryGetValue(id, out var job))
            {
                _jobs[id] = change(job);
            }

            return Task.CompletedTask;
        }
    }
}
