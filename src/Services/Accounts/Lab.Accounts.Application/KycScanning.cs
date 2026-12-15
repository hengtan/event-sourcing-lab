using System.Diagnostics;
using System.Text;
using Lab.SharedKernel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Accounts.Application;

public sealed record KycScanVerdict(bool Clean, string? Code = null, string? Message = null)
{
    public static KycScanVerdict Passed { get; } = new(true);

    public static KycScanVerdict Reject(string code, string message) => new(false, code, message);
}

public interface IKycDocumentScanner
{
    /// <summary>How many leading bytes of the object the scanner needs to see.</summary>
    int PrefixBytes { get; }

    Task<KycScanVerdict> ScanAsync(KycDocument document, ReadOnlyMemory<byte> prefix, CancellationToken ct);
}

/// <summary>
/// A stand-in for an antivirus and a document classifier. It rejects a file whose leading bytes do not match the declared content type,
/// and a file that carries the EICAR test signature, which every real antivirus flags. It proves nothing about real malware.
/// </summary>
public sealed class FakeKycDocumentScanner : IKycDocumentScanner
{
    public const string EicarSignature = @"X5O!P%@AP[4\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*";

    private static readonly byte[] Eicar = Encoding.ASCII.GetBytes(EicarSignature);

    private static readonly Dictionary<string, byte[]> Magic = new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
        ["application/pdf"] = "%PDF-"u8.ToArray(),
        ["image/png"] = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
        ["image/jpeg"] = [0xFF, 0xD8, 0xFF],
    };

    public int PrefixBytes => 64 * 1024;

    public Task<KycScanVerdict> ScanAsync(KycDocument document, ReadOnlyMemory<byte> prefix, CancellationToken ct)
    {
        if (!Magic.TryGetValue(document.ContentType, out var magic) || !prefix.Span.StartsWith(magic))
        {
            return Task.FromResult(KycScanVerdict.Reject("kyc.content_mismatch", $"The file does not start like a {document.ContentType}."));
        }

        return Task.FromResult(prefix.Span.IndexOf(Eicar) >= 0
            ? KycScanVerdict.Reject("kyc.malware_detected", "The scanner flagged the file.")
            : KycScanVerdict.Passed);
    }
}

public enum KycScanOutcome
{
    Idle,
    Verified,
    Rejected,
    Released,
    Lost,
}

/// <summary>
/// One pass of the KYC worker: it closes uploads whose window ran out, aborting every multipart upload still open for their key, then
/// scans one pending document. Every step can run twice. Closing
/// an upload is conditional on the row still being uploading, and a decision is conditional on the worker still holding its attempt, so a
/// worker that stalled past its lease loses the race instead of overwriting the decision of the one that took over. A document that fails
/// every scan attempt is rejected, never verified: the scan fails closed.
/// </summary>
public sealed class KycScanProcessor(
    IKycDocumentStore store, IKycObjectStore objects, IKycDocumentScanner scanner, KycDocumentOptions options, TimeProvider clock,
    ILogger<KycScanProcessor> logger)
{
    public async Task<int> ExpireStaleUploadsAsync(CancellationToken ct)
    {
        var expired = 0;
        foreach (var stale in await store.StaleUploadsAsync(clock.GetUtcNow(), 20, ct))
        {
            var size = await objects.SizeAsync(stale.ObjectKey, ct);
            if (size == stale.SizeBytes)
            {
                await store.MarkUploadedAsync(stale.Id, clock.GetUtcNow(), ct);
                continue;
            }

            foreach (var open in await objects.ListOpenUploadsAsync(stale.ObjectKey, ct))
            {
                await objects.AbortMultipartAsync(open.Key, open.UploadId, ct);
            }

            if (stale.UploadId.Length > 0)
            {
                await objects.AbortMultipartAsync(stale.ObjectKey, stale.UploadId, ct);
            }

            if (await store.ExpireAsync(stale.Id, clock.GetUtcNow(), ct))
            {
                expired++;
            }
        }

        return expired;
    }

    public async Task<KycScanOutcome> ScanOnceAsync(CancellationToken ct)
    {
        var document = await store.ClaimForScanAsync(clock.GetUtcNow(), options.ScanLease, ct);
        if (document is null)
        {
            return KycScanOutcome.Idle;
        }

        using var activity = LabTelemetry.Source.StartActivity("kyc-scan", ActivityKind.Internal);
        activity?.SetTag("kyc.document_id", document.Id.ToString());
        activity?.SetTag("kyc.attempt", document.ScanAttempts);
        if (document.ScanAttempts > options.MaxScanAttempts)
        {
            return await DecideAsync(document, KycScanVerdict.Reject(KycDocumentErrors.ScanGaveUp.Code, KycDocumentErrors.ScanGaveUp.Message), ct);
        }

        try
        {
            var size = await objects.SizeAsync(document.ObjectKey, ct);
            var verdict = size != document.SizeBytes
                ? KycScanVerdict.Reject(KycDocumentErrors.SizeMismatch.Code, KycDocumentErrors.SizeMismatch.Message)
                : await scanner.ScanAsync(document, await objects.ReadPrefixAsync(document.ObjectKey, scanner.PrefixBytes, ct), ct);
            return await DecideAsync(document, verdict, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "KYC scan of {DocumentId} attempt {Attempt} failed", document.Id, document.ScanAttempts);
            return await store.ReleaseAsync(document.Id, document.ScanAttempts, clock.GetUtcNow() + options.PollInterval * document.ScanAttempts, CancellationToken.None)
                ? KycScanOutcome.Released
                : KycScanOutcome.Lost;
        }
    }

    private async Task<KycScanOutcome> DecideAsync(KycDocument document, KycScanVerdict verdict, CancellationToken ct)
    {
        var status = verdict.Clean ? KycDocumentStatus.Verified : KycDocumentStatus.Rejected;
        var applied = await store.DecideAsync(document.Id, document.ScanAttempts, status, verdict.Code, verdict.Message, clock.GetUtcNow(), ct);
        if (!applied)
        {
            return KycScanOutcome.Lost;
        }

        if (verdict.Clean)
        {
            return KycScanOutcome.Verified;
        }

        await DiscardAsync(document, CancellationToken.None);
        return KycScanOutcome.Rejected;
    }

    /// <summary>
    /// A rejected document gives its quota slot back, so its bytes must leave the bucket too; otherwise a customer could fill the bucket
    /// by uploading files that are rejected. A delete that fails is logged and the row stays rejected, because the decision is already final.
    /// </summary>
    private async Task DiscardAsync(KycDocument document, CancellationToken ct)
    {
        try
        {
            await objects.DeleteAsync(document.ObjectKey, ct);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "The object of the rejected KYC document {DocumentId} could not be deleted", document.Id);
        }
    }
}

public sealed class KycScanWorker(KycScanProcessor processor, IKycObjectStore objects, KycDocumentOptions options, ILogger<KycScanWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.WorkerEnabled || !objects.Available)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await objects.PrepareAsync(stoppingToken);
                break;
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(e, "The KYC bucket is not ready yet");
                await Task.Delay(options.PollInterval * 5, stoppingToken);
            }
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var outcome = KycScanOutcome.Idle;
            try
            {
                await processor.ExpireStaleUploadsAsync(stoppingToken);
                outcome = await processor.ScanOnceAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(e, "The KYC worker could not reach its stores");
            }

            if (outcome is KycScanOutcome.Idle or KycScanOutcome.Released)
            {
                await Task.Delay(options.PollInterval, stoppingToken);
            }
        }
    }
}

public sealed class InMemoryKycDocumentStore : IKycDocumentStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, KycDocument> _documents = [];

    public Task<KycDocument?> GetAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_documents.GetValueOrDefault(id));
        }
    }

    public Task<KycDocument?> FindByKeyAsync(string tenantId, Guid holderId, string idempotencyKey, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(FindByKey(tenantId, holderId, idempotencyKey));
        }
    }

    public Task<KycCreateResult> CreateAsync(KycDocument document, int maxDocuments, long maxBytes, CancellationToken ct)
    {
        lock (_gate)
        {
            var existing = FindByKey(document.TenantId, document.HolderId, document.IdempotencyKey);
            var held = _documents.Values
                .Where(d => d.TenantId == document.TenantId && d.HolderId == document.HolderId && KycDocumentStatus.CountsAgainstQuota.Contains(d.Status))
                .ToList();
            var usage = new KycUsage(held.Count, held.Sum(d => d.SizeBytes));
            if (existing is not null)
            {
                return Task.FromResult(new KycCreateResult(KycCreateOutcome.Existing, existing, usage));
            }

            if (usage.Documents + 1 > maxDocuments || usage.Bytes + document.SizeBytes > maxBytes)
            {
                return Task.FromResult(new KycCreateResult(KycCreateOutcome.QuotaExceeded, null, usage));
            }

            _documents[document.Id] = document;
            return Task.FromResult(new KycCreateResult(KycCreateOutcome.Created, document, usage with
            {
                Documents = usage.Documents + 1, Bytes = usage.Bytes + document.SizeBytes,
            }));
        }
    }

    public Task<bool> AttachUploadAsync(Guid id, string uploadId, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_documents.TryGetValue(id, out var document) || document.Status != KycDocumentStatus.Uploading || document.UploadId.Length > 0)
            {
                return Task.FromResult(false);
            }

            _documents[id] = document with { UploadId = uploadId };
            return Task.FromResult(true);
        }
    }

    public Task<bool> MarkUploadedAsync(Guid id, DateTimeOffset at, CancellationToken ct) =>
        Move(id, KycDocumentStatus.Pending, d => d.Status == KycDocumentStatus.Uploading, d => d with { UploadedAt = at, LeaseUntil = null });

    public Task<KycDocument?> ClaimForScanAsync(DateTimeOffset now, TimeSpan lease, CancellationToken ct)
    {
        lock (_gate)
        {
            var next = _documents.Values
                .Where(d => (d.Status == KycDocumentStatus.Pending || d.Status == KycDocumentStatus.Scanning) && (d.LeaseUntil is null || d.LeaseUntil <= now))
                .OrderBy(d => d.UploadedAt)
                .FirstOrDefault();
            if (next is null)
            {
                return Task.FromResult<KycDocument?>(null);
            }

            var claimed = next with { Status = KycDocumentStatus.Scanning, ScanAttempts = next.ScanAttempts + 1, LeaseUntil = now + lease };
            _documents[claimed.Id] = claimed;
            return Task.FromResult<KycDocument?>(claimed);
        }
    }

    public Task<bool> ReleaseAsync(Guid id, int attempt, DateTimeOffset notBefore, CancellationToken ct) =>
        Move(id, KycDocumentStatus.Pending, d => d.Status == KycDocumentStatus.Scanning && d.ScanAttempts == attempt, d => d with { LeaseUntil = notBefore });

    public Task<bool> DecideAsync(Guid id, int attempt, string status, string? code, string? message, DateTimeOffset at, CancellationToken ct) =>
        status is not (KycDocumentStatus.Verified or KycDocumentStatus.Rejected)
            ? throw new ArgumentException("A scan decides verified or rejected.", nameof(status))
            : Move(id, status, d => d.Status == KycDocumentStatus.Scanning && d.ScanAttempts == attempt,
            d => d with { LeaseUntil = null, DecidedAt = at, RejectionCode = code, RejectionMessage = message });

    public Task<IReadOnlyList<KycDocument>> StaleUploadsAsync(DateTimeOffset now, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<KycDocument> stale = _documents.Values
                .Where(d => d.Status == KycDocumentStatus.Uploading && d.UploadExpiresAt <= now)
                .OrderBy(d => d.UploadExpiresAt)
                .Take(limit)
                .ToList();
            return Task.FromResult(stale);
        }
    }

    public Task<bool> ExpireAsync(Guid id, DateTimeOffset at, CancellationToken ct) =>
        Move(id, KycDocumentStatus.Expired, d => d.Status == KycDocumentStatus.Uploading, d => d with { DecidedAt = at });

    private KycDocument? FindByKey(string tenantId, Guid holderId, string key) =>
        _documents.Values.FirstOrDefault(d => d.TenantId == tenantId && d.HolderId == holderId && d.IdempotencyKey == key);

    private Task<bool> Move(Guid id, string to, Func<KycDocument, bool> when, Func<KycDocument, KycDocument> change)
    {
        lock (_gate)
        {
            if (!_documents.TryGetValue(id, out var document) || !when(document) || !KycDocumentStateMachine.CanMove(document.Status, to))
            {
                return Task.FromResult(false);
            }

            _documents[id] = change(document) with { Status = to };
            return Task.FromResult(true);
        }
    }
}
