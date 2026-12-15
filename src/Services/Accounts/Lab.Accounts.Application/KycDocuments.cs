using System.Text;
using Lab.SharedKernel;

namespace Lab.Accounts.Application;

public static class KycDocumentStatus
{
    public const string Uploading = "uploading";
    public const string Pending = "pending";
    public const string Scanning = "scanning";
    public const string Verified = "verified";
    public const string Rejected = "rejected";
    public const string Expired = "expired";

    public static readonly IReadOnlySet<string> Terminal = new HashSet<string>(StringComparer.Ordinal) { Verified, Rejected, Expired };

    /// <summary>The statuses that still hold a slot of the customer's quota: everything except a rejected or expired document.</summary>
    public static readonly IReadOnlySet<string> CountsAgainstQuota = new HashSet<string>(StringComparer.Ordinal) { Uploading, Pending, Scanning, Verified };
}

/// <summary>
/// Every move a KYC document may make. A store applies a move only when the document is still in the source status, so a repeated or
/// late move finds nothing to change instead of overwriting a decision.
/// </summary>
public static class KycDocumentStateMachine
{
    private static readonly Dictionary<string, IReadOnlySet<string>> Moves = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
    {
        [KycDocumentStatus.Uploading] = new HashSet<string>(StringComparer.Ordinal) { KycDocumentStatus.Pending, KycDocumentStatus.Expired },
        [KycDocumentStatus.Pending] = new HashSet<string>(StringComparer.Ordinal) { KycDocumentStatus.Scanning },
        [KycDocumentStatus.Scanning] = new HashSet<string>(StringComparer.Ordinal)
        {
            KycDocumentStatus.Scanning, KycDocumentStatus.Pending, KycDocumentStatus.Verified, KycDocumentStatus.Rejected,
        },
    };

    public static bool CanMove(string from, string to) => Moves.TryGetValue(from, out var targets) && targets.Contains(to);
}

/// <summary>
/// The metadata row of one KYC document. <see cref="UploadId"/> is the multipart upload the object store opened for it, empty while the
/// row exists but the upload was not opened yet; it never leaves the service. <see cref="LeaseUntil"/> is the lease of the worker scanning it, or the earliest time a released document may be taken again.
/// </summary>
public sealed record KycDocument(
    Guid Id,
    string TenantId,
    Guid HolderId,
    string IdempotencyKey,
    string Fingerprint,
    string Kind,
    string FileName,
    string ContentType,
    long SizeBytes,
    long PartSize,
    int PartCount,
    string ObjectKey,
    string UploadId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UploadExpiresAt,
    string Status = KycDocumentStatus.Uploading,
    int ScanAttempts = 0,
    DateTimeOffset? LeaseUntil = null,
    DateTimeOffset? UploadedAt = null,
    DateTimeOffset? DecidedAt = null,
    string? RejectionCode = null,
    string? RejectionMessage = null);

public sealed record KycUsage(int Documents, long Bytes);

public enum KycCreateOutcome
{
    Created,
    Existing,
    QuotaExceeded,
}

public sealed record KycCreateResult(KycCreateOutcome Outcome, KycDocument? Document, KycUsage Usage);

public interface IKycDocumentStore
{
    Task<KycDocument?> GetAsync(Guid id, CancellationToken ct);

    Task<KycDocument?> FindByKeyAsync(string tenantId, Guid holderId, string idempotencyKey, CancellationToken ct);

    /// <summary>
    /// Stores the document unless the customer already has one under the same Idempotency-Key (then that one comes back) or the new one
    /// would take the customer past <paramref name="maxDocuments"/> or <paramref name="maxBytes"/>. The check and the insert are one atomic
    /// step per customer, so two concurrent starts cannot both slip under the quota.
    /// </summary>
    Task<KycCreateResult> CreateAsync(KycDocument document, int maxDocuments, long maxBytes, CancellationToken ct);

    /// <summary>Records the multipart upload opened for a row that had none yet. False when another request attached one first.</summary>
    Task<bool> AttachUploadAsync(Guid id, string uploadId, CancellationToken ct);

    /// <summary>uploading to pending. False when the document had already left uploading.</summary>
    Task<bool> MarkUploadedAsync(Guid id, DateTimeOffset at, CancellationToken ct);

    /// <summary>
    /// Atomically takes the oldest pending document whose not-before time has passed, or a scanning one whose worker lease ran out, marks it
    /// scanning with a new lease and counts the attempt.
    /// </summary>
    Task<KycDocument?> ClaimForScanAsync(DateTimeOffset now, TimeSpan lease, CancellationToken ct);

    /// <summary>scanning to pending, only for the worker that still holds <paramref name="attempt"/>.</summary>
    Task<bool> ReleaseAsync(Guid id, int attempt, DateTimeOffset notBefore, CancellationToken ct);

    /// <summary>
    /// scanning to verified or rejected, only for the worker that still holds <paramref name="attempt"/>. A worker whose lease expired and
    /// whose document another worker took cannot overwrite that worker's decision.
    /// </summary>
    Task<bool> DecideAsync(Guid id, int attempt, string status, string? code, string? message, DateTimeOffset at, CancellationToken ct);

    Task<IReadOnlyList<KycDocument>> StaleUploadsAsync(DateTimeOffset now, int limit, CancellationToken ct);

    /// <summary>uploading to expired. False when the document had already left uploading.</summary>
    Task<bool> ExpireAsync(Guid id, DateTimeOffset at, CancellationToken ct);
}

public sealed record KycUploadedPart(int PartNumber, string ETag, long Size);

public sealed record KycOpenUpload(string Key, string UploadId);

/// <summary>An S3-compatible bucket that takes multipart uploads straight from the client through pre-signed part URLs.</summary>
public interface IKycObjectStore
{
    bool Available { get; }

    /// <summary>Creates the bucket when missing.</summary>
    Task PrepareAsync(CancellationToken ct);

    /// <summary>Every multipart upload still open for exactly this key, including one opened by a request that died before recording it.</summary>
    Task<IReadOnlyList<KycOpenUpload>> ListOpenUploadsAsync(string key, CancellationToken ct);

    Task<string> StartMultipartAsync(string key, string contentType, CancellationToken ct);

    /// <summary>
    /// A PUT URL for one part that signs <paramref name="size"/> as the Content-Length, so the bucket refuses a body of any other size
    /// instead of storing it until the upload expires.
    /// </summary>
    Uri PresignPart(string key, string uploadId, int partNumber, long size, TimeSpan ttl);

    /// <summary>The parts the store holds for the upload, ordered by number, or null when the upload no longer exists.</summary>
    Task<IReadOnlyList<KycUploadedPart>?> ListPartsAsync(string key, string uploadId, CancellationToken ct);

    /// <summary>Joins the parts into the object. False when the upload no longer exists, because it was completed or aborted before.</summary>
    Task<bool> CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<KycUploadedPart> parts, CancellationToken ct);

    Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct);

    /// <summary>The size of the stored object, or null when there is none.</summary>
    Task<long?> SizeAsync(string key, CancellationToken ct);

    Task<byte[]> ReadPrefixAsync(string key, int bytes, CancellationToken ct);

    /// <summary>Removes the stored object. Removing one that does not exist is not an error.</summary>
    Task DeleteAsync(string key, CancellationToken ct);

    Uri PresignGet(string key, string fileName, string contentType, TimeSpan ttl);
}

public sealed class UnavailableKycObjectStore : IKycObjectStore
{
    public bool Available => false;

    public Task PrepareAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyList<KycOpenUpload>> ListOpenUploadsAsync(string key, CancellationToken ct) => throw Missing();

    public Task<string> StartMultipartAsync(string key, string contentType, CancellationToken ct) => throw Missing();

    public Uri PresignPart(string key, string uploadId, int partNumber, long size, TimeSpan ttl) => throw Missing();

    public Task<IReadOnlyList<KycUploadedPart>?> ListPartsAsync(string key, string uploadId, CancellationToken ct) => throw Missing();

    public Task<bool> CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<KycUploadedPart> parts, CancellationToken ct) => throw Missing();

    public Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct) => throw Missing();

    public Task<long?> SizeAsync(string key, CancellationToken ct) => throw Missing();

    public Task<byte[]> ReadPrefixAsync(string key, int bytes, CancellationToken ct) => throw Missing();

    public Task DeleteAsync(string key, CancellationToken ct) => throw Missing();

    public Uri PresignGet(string key, string fileName, string contentType, TimeSpan ttl) => throw Missing();

    private static InvalidOperationException Missing() => new("No KYC object store is configured.");
}

public sealed record KycDocumentOptions(
    long MaxBytes,
    long PartSize,
    IReadOnlySet<string> ContentTypes,
    IReadOnlySet<string> Kinds,
    int MaxDocumentsPerCustomer,
    long MaxBytesPerCustomer,
    TimeSpan PartUrlTtl,
    TimeSpan DownloadUrlTtl,
    TimeSpan UploadWindow,
    TimeSpan ScanLease,
    int MaxScanAttempts,
    TimeSpan PollInterval,
    bool WorkerEnabled)
{
    /// <summary>S3 refuses a part smaller than 5 MiB unless it is the last one, so no plan may cut smaller parts.</summary>
    public const long MinPartSize = 5L * 1024 * 1024;

    public const int MaxParts = 10_000;

    public static KycDocumentOptions Default { get; } = new(
        MaxBytes: 20L * 1024 * 1024,
        PartSize: MinPartSize,
        ContentTypes: new HashSet<string>(StringComparer.Ordinal) { "application/pdf", "image/jpeg", "image/png" },
        Kinds: new HashSet<string>(StringComparer.Ordinal) { "identity-front", "identity-back", "proof-of-address", "selfie" },
        MaxDocumentsPerCustomer: 10,
        MaxBytesPerCustomer: 100L * 1024 * 1024,
        PartUrlTtl: TimeSpan.FromMinutes(15),
        DownloadUrlTtl: TimeSpan.FromSeconds(60),
        UploadWindow: TimeSpan.FromHours(24),
        ScanLease: TimeSpan.FromMinutes(1),
        MaxScanAttempts: 5,
        PollInterval: TimeSpan.FromSeconds(1),
        WorkerEnabled: true);
}

public sealed record KycUploadRequest(string TenantId, Guid HolderId, string IdempotencyKey, string? Kind, string? FileName, string? ContentType, long SizeBytes);

public sealed record KycPendingPart(int PartNumber, long Size, Uri Url, DateTimeOffset UrlExpiresAt);

/// <summary>Where an upload stands: the parts the store already holds and a fresh pre-signed URL for every part still missing.</summary>
public sealed record KycUploadSession(KycDocument Document, IReadOnlyList<KycUploadedPart> UploadedParts, IReadOnlyList<KycPendingPart> PendingParts);

public sealed record KycDocumentView(KycDocument Document, Uri? DownloadUrl, DateTimeOffset? DownloadExpiresAt);

public static class KycDocumentErrors
{
    public static readonly Error Unavailable = Error.Unavailable("kyc.unavailable", "KYC uploads need an object store, and none is configured.");
    public static readonly Error UnsupportedKind = Error.Validation("kyc.unsupported_kind", "kind must be identity-front, identity-back, proof-of-address or selfie.");
    public static readonly Error UnsupportedContentType = Error.Validation("kyc.unsupported_content_type", "contentType must be application/pdf, image/jpeg or image/png.");
    public static readonly Error InvalidFileName = Error.Validation("kyc.invalid_file_name", "fileName must have 1 to 120 characters, without control characters or path separators.");
    public static readonly Error Empty = Error.Validation("kyc.empty", "sizeBytes must be at least 1.");
    public static readonly Error KeyReused = Error.Conflict("kyc.idempotency_key_reused", "This Idempotency-Key already started an upload of another file.");
    public static readonly Error NotUploading = Error.Conflict("kyc.not_uploading", "The upload is no longer open.");
    public static readonly Error UploadExpired = Error.Conflict("kyc.upload_expired", "The upload window closed before the upload was completed. Start a new upload.");

    public static Error TooLarge(long max) => Error.Validation("kyc.too_large", $"A document has at most {max} bytes.");

    public static Error QuotaExceeded(KycUsage usage, int maxDocuments, long maxBytes) => Error.BusinessRule(
        "kyc.quota_exceeded",
        $"The customer holds {usage.Documents} documents and {usage.Bytes} bytes, and the quota is {maxDocuments} documents and {maxBytes} bytes.");

    public static Error Incomplete(IEnumerable<int> missing) =>
        Error.Conflict("kyc.upload_incomplete", $"Parts still missing or of the wrong size: {string.Join(',', missing)}.");

    public static readonly Error SizeMismatch = Error.Conflict("kyc.size_mismatch", "The stored object does not have the size the upload declared.");
    public static readonly Error ScanGaveUp = Error.Failure("kyc.scan_gave_up", "The scan failed on every attempt, so the document was rejected.");
}

/// <summary>How a declared size is cut: every part has <see cref="PartSize"/> bytes except the last, which takes the remainder.</summary>
public readonly record struct KycPartPlan(long SizeBytes, long PartSize)
{
    public int PartCount => (int)((SizeBytes + PartSize - 1) / PartSize);

    public long SizeOf(int partNumber) => partNumber < PartCount ? PartSize : SizeBytes - (PartSize * (PartCount - 1));

    /// <summary>Part numbers from 1 to <see cref="PartCount"/> that are absent from <paramref name="parts"/> or have a size other than planned.</summary>
    public IReadOnlyList<int> Missing(IReadOnlyList<KycUploadedPart> parts)
    {
        var plan = this;
        var held = parts.GroupBy(p => p.PartNumber).ToDictionary(g => g.Key, g => g.Last().Size);
        return Enumerable.Range(1, PartCount).Where(n => !held.TryGetValue(n, out var size) || size != plan.SizeOf(n)).ToList();
    }
}

/// <summary>
/// Starts, resumes and completes KYC uploads, and answers a document's status. The bytes never pass through the service: the client
/// sends each part straight to the bucket through a pre-signed URL, and only the service holds the bucket credentials.
/// </summary>
public sealed class KycDocuments(IKycDocumentStore store, IKycObjectStore objects, KycDocumentOptions options, TimeProvider clock)
{
    public const string KeyPrefix = "kyc-documents/";

    public bool Available => objects.Available;

    public async Task<Result<KycUploadSession>> StartAsync(KycUploadRequest r, CancellationToken ct)
    {
        if (!objects.Available)
        {
            return KycDocumentErrors.Unavailable;
        }

        var kind = (r.Kind ?? string.Empty).Trim().ToLowerInvariant();
        var contentType = (r.ContentType ?? string.Empty).Trim().ToLowerInvariant();
        var fileName = (r.FileName ?? string.Empty).Trim();
        var invalid = !options.Kinds.Contains(kind) ? KycDocumentErrors.UnsupportedKind
            : !options.ContentTypes.Contains(contentType) ? KycDocumentErrors.UnsupportedContentType
            : !ValidFileName(fileName) ? KycDocumentErrors.InvalidFileName
            : r.SizeBytes < 1 ? KycDocumentErrors.Empty
            : r.SizeBytes > options.MaxBytes ? KycDocumentErrors.TooLarge(options.MaxBytes)
            : null;
        if (invalid is not null)
        {
            return invalid;
        }

        var fingerprint = $"{kind}|{contentType}|{r.SizeBytes}|{fileName}";
        var existing = await store.FindByKeyAsync(r.TenantId, r.HolderId, r.IdempotencyKey, ct);
        if (existing is not null)
        {
            return existing.Fingerprint == fingerprint ? await SessionAsync(existing, ct) : KycDocumentErrors.KeyReused;
        }

        var plan = new KycPartPlan(r.SizeBytes, Math.Max(KycDocumentOptions.MinPartSize, options.PartSize));
        var now = Millis(clock.GetUtcNow());
        var id = Guid.NewGuid();
        var key = $"{KeyPrefix}{r.TenantId}/{r.HolderId}/{id}";
        var created = await store.CreateAsync(
            new KycDocument(id, r.TenantId, r.HolderId, r.IdempotencyKey, fingerprint, kind, fileName, contentType, r.SizeBytes, plan.PartSize,
                plan.PartCount, key, string.Empty, now, now + options.UploadWindow),
            options.MaxDocumentsPerCustomer, options.MaxBytesPerCustomer, ct);

        return created.Outcome switch
        {
            KycCreateOutcome.QuotaExceeded => KycDocumentErrors.QuotaExceeded(created.Usage, options.MaxDocumentsPerCustomer, options.MaxBytesPerCustomer),
            KycCreateOutcome.Existing when created.Document!.Fingerprint != fingerprint => KycDocumentErrors.KeyReused,
            _ => await SessionAsync(created.Document!, ct),
        };
    }

    public async Task<Result<KycUploadSession>> ResumeAsync(KycDocument document, CancellationToken ct)
    {
        if (!objects.Available)
        {
            return KycDocumentErrors.Unavailable;
        }

        return await SessionAsync(document, ct);
    }

    /// <summary>
    /// Joins the parts and moves the document to pending. Safe to repeat: a document that already left uploading comes back as it is, and
    /// an upload the store already joined (the service died between the store and the row) is recognised by the object's size.
    /// </summary>
    public async Task<Result<KycDocument>> CompleteAsync(KycDocument document, CancellationToken ct)
    {
        if (!objects.Available)
        {
            return KycDocumentErrors.Unavailable;
        }

        if (document.Status != KycDocumentStatus.Uploading)
        {
            return document.Status == KycDocumentStatus.Expired ? KycDocumentErrors.UploadExpired : document;
        }

        var now = clock.GetUtcNow();
        if (now >= document.UploadExpiresAt)
        {
            return KycDocumentErrors.UploadExpired;
        }

        if (document.UploadId.Length == 0)
        {
            return KycDocumentErrors.Incomplete(Enumerable.Range(1, document.PartCount));
        }

        var parts = await objects.ListPartsAsync(document.ObjectKey, document.UploadId, ct);
        if (parts is not null)
        {
            var plan = new KycPartPlan(document.SizeBytes, document.PartSize);
            var missing = plan.Missing(parts);
            if (missing.Count > 0)
            {
                return KycDocumentErrors.Incomplete(missing);
            }

            await objects.CompleteMultipartAsync(document.ObjectKey, document.UploadId, parts.Where(p => p.PartNumber <= plan.PartCount).ToList(), ct);
        }

        var size = await objects.SizeAsync(document.ObjectKey, ct);
        if (size is null)
        {
            return KycDocumentErrors.NotUploading;
        }

        if (size != document.SizeBytes)
        {
            return KycDocumentErrors.SizeMismatch;
        }

        await store.MarkUploadedAsync(document.Id, Millis(now), ct);
        return (await store.GetAsync(document.Id, ct))!;
    }

    public Task<KycDocument?> FindAsync(Guid id, CancellationToken ct) => store.GetAsync(id, ct);

    /// <summary>A download URL is handed out only for a verified document, and lives for <see cref="KycDocumentOptions.DownloadUrlTtl"/>.</summary>
    public KycDocumentView View(KycDocument document)
    {
        if (document.Status != KycDocumentStatus.Verified || !objects.Available)
        {
            return new KycDocumentView(document, null, null);
        }

        var url = objects.PresignGet(document.ObjectKey, SafeFileName(document.FileName), document.ContentType, options.DownloadUrlTtl);
        return new KycDocumentView(document, url, clock.GetUtcNow() + options.DownloadUrlTtl);
    }

    private async Task<KycUploadSession> SessionAsync(KycDocument document, CancellationToken ct)
    {
        if (document.Status != KycDocumentStatus.Uploading)
        {
            return new KycUploadSession(document, [], []);
        }

        document = await OpenedAsync(document, ct);
        var plan = new KycPartPlan(document.SizeBytes, document.PartSize);
        var parts = await objects.ListPartsAsync(document.ObjectKey, document.UploadId, ct) ?? [];
        var missing = plan.Missing(parts);
        var held = parts.Where(p => p.PartNumber <= plan.PartCount && !missing.Contains(p.PartNumber)).ToList();
        var now = clock.GetUtcNow();
        var ttl = document.UploadExpiresAt - now < options.PartUrlTtl ? document.UploadExpiresAt - now : options.PartUrlTtl;
        if (ttl <= TimeSpan.Zero)
        {
            return new KycUploadSession(document, held, []);
        }

        var pending = missing
            .Select(n => new KycPendingPart(n, plan.SizeOf(n), objects.PresignPart(document.ObjectKey, document.UploadId, n, plan.SizeOf(n), ttl), now + ttl))
            .ToList();
        return new KycUploadSession(document, held, pending);
    }

    /// <summary>
    /// The row is written before the multipart upload is opened, so the quota and the Idempotency-Key are settled before the bucket is
    /// touched, and the object key of any upload already exists in a row. A row without an upload (the request died in between) gets one
    /// here, on the retry or the resume; if two requests race, the one that loses aborts its own upload and takes the winner's.
    /// </summary>
    private async Task<KycDocument> OpenedAsync(KycDocument document, CancellationToken ct)
    {
        if (document.UploadId.Length > 0)
        {
            return document;
        }

        var uploadId = await objects.StartMultipartAsync(document.ObjectKey, document.ContentType, ct);
        if (await store.AttachUploadAsync(document.Id, uploadId, ct))
        {
            return document with { UploadId = uploadId };
        }

        await objects.AbortMultipartAsync(document.ObjectKey, uploadId, ct);
        return (await store.GetAsync(document.Id, ct))!;
    }

    public static bool ValidFileName(string name) =>
        name.Length is >= 1 and <= 120 && !name.Any(c => char.IsControl(c) || c is '/' or '\\') && name is not "." and not "..";

    /// <summary>The name used in Content-Disposition: ASCII letters, digits, dot, dash and underscore, anything else replaced by an underscore.</summary>
    public static string SafeFileName(string name)
    {
        var safe = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            safe.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        }

        return safe.ToString();
    }

    private static DateTimeOffset Millis(DateTimeOffset at) => DateTimeOffset.FromUnixTimeMilliseconds(at.ToUnixTimeMilliseconds());
}
