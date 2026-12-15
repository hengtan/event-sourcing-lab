using System.Text;
using Lab.Accounts.Application;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Accounts.Tests;

internal sealed class KycClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>An object store that keeps multipart uploads in memory and counts what it was asked to do.</summary>
internal sealed class FakeKycObjectStore : IKycObjectStore
{
    private readonly Dictionary<string, (string Key, SortedDictionary<int, byte[]> Parts)> _uploads = [];
    private readonly Dictionary<string, byte[]> _objects = [];

    public int Started { get; private set; }

    public int Aborted { get; private set; }

    public int Completed { get; private set; }

    public bool FailReads { get; set; }

    public bool FailDeletes { get; set; }

    public List<string> Deleted { get; } = [];

    public bool Available => true;

    public Task PrepareAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyList<KycOpenUpload>> ListOpenUploadsAsync(string key, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<KycOpenUpload>>(_uploads.Where(u => u.Value.Key == key).Select(u => new KycOpenUpload(u.Value.Key, u.Key)).ToList());

    public Task<string> StartMultipartAsync(string key, string contentType, CancellationToken ct)
    {
        Started++;
        var id = Guid.NewGuid().ToString("N");
        _uploads[id] = (key, new SortedDictionary<int, byte[]>());
        return Task.FromResult(id);
    }

    public Uri PresignPart(string key, string uploadId, int partNumber, long size, TimeSpan ttl) =>
        new($"https://bucket.test/{key}?uploadId={uploadId}&partNumber={partNumber}&contentLength={size}&ttl={(int)ttl.TotalSeconds}");

    public bool HasObject(string key) => _objects.ContainsKey(key);

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        if (FailDeletes)
        {
            throw new IOException("the bucket is unreachable");
        }

        _objects.Remove(key);
        Deleted.Add(key);
        return Task.CompletedTask;
    }

    public void PutPart(string uploadId, int number, byte[] bytes) => _uploads[uploadId].Parts[number] = bytes;

    public void PutObject(string key, byte[] bytes) => _objects[key] = bytes;

    public bool HasUpload(string uploadId) => _uploads.ContainsKey(uploadId);

    public Task<IReadOnlyList<KycUploadedPart>?> ListPartsAsync(string key, string uploadId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<KycUploadedPart>?>(_uploads.TryGetValue(uploadId, out var u)
            ? u.Parts.Select(p => new KycUploadedPart(p.Key, $"etag-{p.Key}", p.Value.LongLength)).ToList()
            : null);

    public Task<bool> CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<KycUploadedPart> parts, CancellationToken ct)
    {
        if (!_uploads.Remove(uploadId, out var u))
        {
            return Task.FromResult(false);
        }

        Completed++;
        _objects[key] = parts.SelectMany(p => u.Parts[p.PartNumber]).ToArray();
        return Task.FromResult(true);
    }

    public Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct)
    {
        if (_uploads.Remove(uploadId))
        {
            Aborted++;
        }

        return Task.CompletedTask;
    }

    public Task<long?> SizeAsync(string key, CancellationToken ct) =>
        Task.FromResult(_objects.TryGetValue(key, out var bytes) ? bytes.LongLength : (long?)null);

    public Task<byte[]> ReadPrefixAsync(string key, int bytes, CancellationToken ct) =>
        FailReads ? throw new IOException("the bucket is unreachable") : Task.FromResult(_objects[key].Take(bytes).ToArray());

    public Uri PresignGet(string key, string fileName, string contentType, TimeSpan ttl) =>
        new($"https://bucket.test/{key}?download={fileName}&ttl={(int)ttl.TotalSeconds}");
}

public class KycDocumentTests
{
    private const long MiB = 1024 * 1024;

    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class Rig
    {
        public KycClock Clock { get; } = new(T0);

        public FakeKycObjectStore Objects { get; } = new();

        public InMemoryKycDocumentStore Store { get; } = new();

        public KycDocumentOptions Options { get; init; } = KycDocumentOptions.Default with { PollInterval = TimeSpan.FromSeconds(1) };

        public KycDocuments Service => new(Store, Objects, Options, Clock);

        public KycScanProcessor Processor => new(Store, Objects, new FakeKycDocumentScanner(), Options, Clock, NullLogger<KycScanProcessor>.Instance);
    }

    private static KycUploadRequest Pdf(Guid holder, long size, string? key = null, string tenant = "t1", string contentType = "application/pdf") =>
        new(tenant, holder, key ?? Guid.NewGuid().ToString(), "identity-front", "rg frente.pdf", contentType, size);

    private static byte[] PdfBytes(long size, string? marker = null)
    {
        var bytes = new byte[size];
        "%PDF-1.7\n"u8.CopyTo(bytes);
        if (marker is not null)
        {
            Encoding.ASCII.GetBytes(marker).CopyTo(bytes, 16);
        }

        return bytes;
    }

    private static void UploadParts(Rig rig, KycUploadSession session, byte[] file, params int[] numbers)
    {
        foreach (var n in numbers)
        {
            var offset = (n - 1) * session.Document.PartSize;
            var size = new KycPartPlan(session.Document.SizeBytes, session.Document.PartSize).SizeOf(n);
            rig.Objects.PutPart(session.Document.UploadId, n, file.AsSpan((int)offset, (int)size).ToArray());
        }
    }

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(5 * MiB, 1, 5 * MiB)]
    [InlineData((5 * MiB) + 1, 2, 1)]
    [InlineData(11 * MiB, 3, 1 * MiB)]
    public void A_plan_cuts_full_parts_and_leaves_the_remainder_to_the_last(long size, int parts, long last)
    {
        var plan = new KycPartPlan(size, 5 * MiB);

        plan.PartCount.ShouldBe(parts);
        plan.SizeOf(parts).ShouldBe(last);
        Enumerable.Range(1, parts - 1).ShouldAllBe(n => plan.SizeOf(n) == 5 * MiB);
    }

    [Fact]
    public void A_part_of_the_wrong_size_counts_as_missing_and_a_repeated_part_counts_once()
    {
        var plan = new KycPartPlan(11 * MiB, 5 * MiB);

        plan.Missing([new(1, "a", 5 * MiB), new(2, "b", 4 * MiB), new(3, "c", 1 * MiB)]).ShouldBe([2]);
        plan.Missing([new(1, "a", 5 * MiB), new(1, "a2", 5 * MiB)]).ShouldBe([2, 3]);
    }

    [Theory]
    [InlineData("uploading", "pending", true)]
    [InlineData("uploading", "expired", true)]
    [InlineData("pending", "scanning", true)]
    [InlineData("scanning", "verified", true)]
    [InlineData("scanning", "rejected", true)]
    [InlineData("scanning", "pending", true)]
    [InlineData("uploading", "verified", false)]
    [InlineData("pending", "verified", false)]
    [InlineData("verified", "rejected", false)]
    [InlineData("rejected", "verified", false)]
    [InlineData("expired", "pending", false)]
    [InlineData("verified", "scanning", false)]
    public void The_state_machine_allows_only_the_documented_moves(string from, string to, bool allowed)
    {
        KycDocumentStateMachine.CanMove(from, to).ShouldBe(allowed);
    }

    [Theory]
    [InlineData("passport", "application/pdf", "a.pdf", 10, "kyc.unsupported_kind")]
    [InlineData("selfie", "image/gif", "a.gif", 10, "kyc.unsupported_content_type")]
    [InlineData("selfie", "image/png", "../etc/passwd", 10, "kyc.invalid_file_name")]
    [InlineData("selfie", "image/png", "a\u0000.png", 10, "kyc.invalid_file_name")]
    [InlineData("selfie", "image/png", "a.png", 0, "kyc.empty")]
    [InlineData("selfie", "image/png", "a.png", (20 * MiB) + 1, "kyc.too_large")]
    public async Task A_start_outside_the_limits_is_refused_before_the_store_opens_an_upload(
        string kind, string contentType, string fileName, long size, string code)
    {
        var rig = new Rig();

        var result = await rig.Service.StartAsync(new KycUploadRequest("t1", Guid.NewGuid(), "k", kind, fileName, contentType, size), CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe(code);
        rig.Objects.Started.ShouldBe(0);
    }

    [Fact]
    public async Task A_start_hands_out_one_pre_signed_url_per_part_and_a_repeated_start_returns_the_same_upload()
    {
        var rig = new Rig();
        var holder = Guid.NewGuid();

        var first = (await rig.Service.StartAsync(Pdf(holder, 11 * MiB, "key-1"), CancellationToken.None)).Value;
        var again = (await rig.Service.StartAsync(Pdf(holder, 11 * MiB, "key-1"), CancellationToken.None)).Value;
        var reused = await rig.Service.StartAsync(Pdf(holder, 12 * MiB, "key-1"), CancellationToken.None);

        first.Document.Status.ShouldBe(KycDocumentStatus.Uploading);
        first.PendingParts.Select(p => p.PartNumber).ShouldBe([1, 2, 3]);
        first.PendingParts.Select(p => p.Size).ShouldBe([5 * MiB, 5 * MiB, 1 * MiB]);
        first.PendingParts.ShouldAllBe(p => p.UrlExpiresAt == T0 + rig.Options.PartUrlTtl);
        first.PendingParts.ShouldAllBe(p => p.Url.Query.Contains($"contentLength={p.Size}&"));
        again.Document.Id.ShouldBe(first.Document.Id);
        rig.Objects.Started.ShouldBe(1);
        reused.Error.Code.ShouldBe("kyc.idempotency_key_reused");
    }

    [Fact]
    public async Task Resuming_lists_the_parts_already_stored_and_signs_only_the_missing_ones()
    {
        var rig = new Rig();
        var file = PdfBytes(11 * MiB);
        var session = (await rig.Service.StartAsync(Pdf(Guid.NewGuid(), file.LongLength), CancellationToken.None)).Value;
        UploadParts(rig, session, file, 1, 3);

        var resumed = (await rig.Service.ResumeAsync(session.Document, CancellationToken.None)).Value;

        resumed.UploadedParts.Select(p => p.PartNumber).ShouldBe([1, 3]);
        resumed.PendingParts.ShouldHaveSingleItem().PartNumber.ShouldBe(2);
    }

    [Fact]
    public async Task A_part_url_never_outlives_the_upload_window()
    {
        var rig = new Rig { Options = KycDocumentOptions.Default with { UploadWindow = TimeSpan.FromMinutes(30) } };
        var session = (await rig.Service.StartAsync(Pdf(Guid.NewGuid(), 10), CancellationToken.None)).Value;
        rig.Clock.Now = T0.AddMinutes(25);

        var resumed = (await rig.Service.ResumeAsync(session.Document, CancellationToken.None)).Value;

        resumed.PendingParts.ShouldHaveSingleItem().UrlExpiresAt.ShouldBe(T0.AddMinutes(30));
    }

    [Fact]
    public async Task Completing_with_a_part_missing_is_refused_and_completing_twice_is_harmless()
    {
        var rig = new Rig();
        var file = PdfBytes(11 * MiB);
        var session = (await rig.Service.StartAsync(Pdf(Guid.NewGuid(), file.LongLength), CancellationToken.None)).Value;
        UploadParts(rig, session, file, 1, 3);

        var early = await rig.Service.CompleteAsync(session.Document, CancellationToken.None);
        early.Error.Code.ShouldBe("kyc.upload_incomplete");
        early.Error.Message.ShouldContain(": 2.");

        UploadParts(rig, session, file, 2);
        var done = (await rig.Service.CompleteAsync(session.Document, CancellationToken.None)).Value;
        var twice = (await rig.Service.CompleteAsync(session.Document, CancellationToken.None)).Value;

        done.Status.ShouldBe(KycDocumentStatus.Pending);
        twice.Status.ShouldBe(KycDocumentStatus.Pending);
        rig.Objects.Completed.ShouldBe(1);
    }

    [Fact]
    public async Task A_complete_that_the_store_finished_before_a_crash_is_recognised_by_the_object_size()
    {
        var rig = new Rig();
        var file = PdfBytes(100);
        var session = (await rig.Service.StartAsync(Pdf(Guid.NewGuid(), file.LongLength), CancellationToken.None)).Value;
        UploadParts(rig, session, file, 1);
        await rig.Objects.CompleteMultipartAsync(session.Document.ObjectKey, session.Document.UploadId, [new(1, "e", 100)], CancellationToken.None);

        var done = await rig.Service.CompleteAsync(session.Document, CancellationToken.None);

        done.Value.Status.ShouldBe(KycDocumentStatus.Pending);
    }

    [Fact]
    public async Task The_quota_counts_live_documents_and_a_refused_start_never_touches_the_bucket()
    {
        var rig = new Rig { Options = KycDocumentOptions.Default with { MaxDocumentsPerCustomer = 2, MaxBytesPerCustomer = 1000 } };
        var holder = Guid.NewGuid();
        await rig.Service.StartAsync(Pdf(holder, 400), CancellationToken.None);
        await rig.Service.StartAsync(Pdf(holder, 400), CancellationToken.None);

        var third = await rig.Service.StartAsync(Pdf(holder, 10), CancellationToken.None);
        var otherCustomer = await rig.Service.StartAsync(Pdf(Guid.NewGuid(), 400), CancellationToken.None);
        var sameHolderOtherTenant = await rig.Service.StartAsync(Pdf(holder, 400, tenant: "t2"), CancellationToken.None);

        third.Error.Code.ShouldBe("kyc.quota_exceeded");
        rig.Objects.Started.ShouldBe(4);
        rig.Objects.Aborted.ShouldBe(0);
        otherCustomer.IsSuccess.ShouldBeTrue();
        sameHolderOtherTenant.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_byte_quota_refuses_a_document_that_would_cross_it()
    {
        var rig = new Rig { Options = KycDocumentOptions.Default with { MaxBytesPerCustomer = 1000 } };
        var holder = Guid.NewGuid();
        await rig.Service.StartAsync(Pdf(holder, 600), CancellationToken.None);

        (await rig.Service.StartAsync(Pdf(holder, 401), CancellationToken.None)).Error.Code.ShouldBe("kyc.quota_exceeded");
        (await rig.Service.StartAsync(Pdf(holder, 400), CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    private static async Task<KycDocument> UploadedAsync(Rig rig, byte[] file, string contentType = "application/pdf", Guid? holder = null)
    {
        var session = (await rig.Service.StartAsync(Pdf(holder ?? Guid.NewGuid(), file.LongLength, contentType: contentType), CancellationToken.None)).Value;
        UploadParts(rig, session, file, Enumerable.Range(1, session.Document.PartCount).ToArray());
        return (await rig.Service.CompleteAsync(session.Document, CancellationToken.None)).Value;
    }

    [Fact]
    public async Task A_clean_document_is_verified_and_only_then_gets_a_short_lived_download_url()
    {
        var rig = new Rig();
        var document = await UploadedAsync(rig, PdfBytes(300));
        rig.Service.View(document).DownloadUrl.ShouldBeNull();

        (await rig.Processor.ScanOnceAsync(CancellationToken.None)).ShouldBe(KycScanOutcome.Verified);
        (await rig.Processor.ScanOnceAsync(CancellationToken.None)).ShouldBe(KycScanOutcome.Idle);

        var verified = (await rig.Store.GetAsync(document.Id, CancellationToken.None))!;
        verified.Status.ShouldBe(KycDocumentStatus.Verified);
        var view = rig.Service.View(verified);
        view.DownloadUrl!.Query.ShouldContain("download=rg_frente.pdf");
        view.DownloadExpiresAt.ShouldBe(T0 + TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task A_file_that_does_not_match_its_type_and_one_with_the_eicar_signature_are_rejected()
    {
        var rig = new Rig();
        var mismatch = await UploadedAsync(rig, PdfBytes(300), contentType: "image/png");
        var infected = await UploadedAsync(rig, PdfBytes(300, FakeKycDocumentScanner.EicarSignature));

        (await rig.Processor.ScanOnceAsync(CancellationToken.None)).ShouldBe(KycScanOutcome.Rejected);
        (await rig.Processor.ScanOnceAsync(CancellationToken.None)).ShouldBe(KycScanOutcome.Rejected);

        (await rig.Store.GetAsync(mismatch.Id, CancellationToken.None))!.RejectionCode.ShouldBe("kyc.content_mismatch");
        var rejected = (await rig.Store.GetAsync(infected.Id, CancellationToken.None))!;
        rejected.RejectionCode.ShouldBe("kyc.malware_detected");
        rig.Service.View(rejected).DownloadUrl.ShouldBeNull();
        rig.Objects.HasObject(mismatch.ObjectKey).ShouldBeFalse();
        rig.Objects.HasObject(infected.ObjectKey).ShouldBeFalse();
    }

    [Fact]
    public async Task A_verified_document_keeps_its_object_and_a_rejection_stays_final_when_the_delete_fails()
    {
        var rig = new Rig();
        var clean = await UploadedAsync(rig, PdfBytes(300));
        (await rig.Processor.ScanOnceAsync(CancellationToken.None)).ShouldBe(KycScanOutcome.Verified);
        rig.Objects.HasObject(clean.ObjectKey).ShouldBeTrue();
        rig.Objects.Deleted.ShouldBeEmpty();

        var infected = await UploadedAsync(rig, PdfBytes(300, FakeKycDocumentScanner.EicarSignature));
        rig.Objects.FailDeletes = true;
        (await rig.Processor.ScanOnceAsync(CancellationToken.None)).ShouldBe(KycScanOutcome.Rejected);
        (await rig.Store.GetAsync(infected.Id, CancellationToken.None))!.Status.ShouldBe(KycDocumentStatus.Rejected);
    }

    [Fact]
    public async Task A_scan_that_keeps_failing_is_retried_with_backoff_and_then_rejected_never_verified()
    {
        var rig = new Rig { Options = KycDocumentOptions.Default with { MaxScanAttempts = 2, PollInterval = TimeSpan.FromSeconds(1) } };
        var document = await UploadedAsync(rig, PdfBytes(300));
        rig.Objects.FailReads = true;

        (await rig.Processor.ScanOnceAsync(CancellationToken.None)).ShouldBe(KycScanOutcome.Released);
        (await rig.Processor.ScanOnceAsync(CancellationToken.None)).ShouldBe(KycScanOutcome.Idle);
        rig.Clock.Now += TimeSpan.FromSeconds(1);
        (await rig.Processor.ScanOnceAsync(CancellationToken.None)).ShouldBe(KycScanOutcome.Released);
        rig.Clock.Now += TimeSpan.FromSeconds(2);
        (await rig.Processor.ScanOnceAsync(CancellationToken.None)).ShouldBe(KycScanOutcome.Rejected);

        var gaveUp = (await rig.Store.GetAsync(document.Id, CancellationToken.None))!;
        gaveUp.Status.ShouldBe(KycDocumentStatus.Rejected);
        gaveUp.RejectionCode.ShouldBe("kyc.scan_gave_up");
        gaveUp.ScanAttempts.ShouldBe(3);
    }

    [Fact]
    public async Task A_worker_that_lost_its_lease_cannot_overwrite_the_decision_of_the_worker_that_took_over()
    {
        var rig = new Rig();
        var document = await UploadedAsync(rig, PdfBytes(300));
        var stalled = (await rig.Store.ClaimForScanAsync(T0, TimeSpan.FromSeconds(30), CancellationToken.None))!;
        (await rig.Store.ClaimForScanAsync(T0.AddSeconds(10), TimeSpan.FromSeconds(30), CancellationToken.None)).ShouldBeNull();

        rig.Clock.Now = T0.AddSeconds(31);
        (await rig.Processor.ScanOnceAsync(CancellationToken.None)).ShouldBe(KycScanOutcome.Verified);

        (await rig.Store.DecideAsync(document.Id, stalled.ScanAttempts, KycDocumentStatus.Rejected, "late", "late", T0.AddSeconds(40), CancellationToken.None))
            .ShouldBeFalse();
        (await rig.Store.ReleaseAsync(document.Id, stalled.ScanAttempts, T0, CancellationToken.None)).ShouldBeFalse();
        (await rig.Store.GetAsync(document.Id, CancellationToken.None))!.Status.ShouldBe(KycDocumentStatus.Verified);
    }

    [Fact]
    public async Task An_upload_left_open_past_its_window_is_aborted_expired_and_frees_its_quota()
    {
        var rig = new Rig { Options = KycDocumentOptions.Default with { MaxDocumentsPerCustomer = 1, UploadWindow = TimeSpan.FromMinutes(10) } };
        var holder = Guid.NewGuid();
        var session = (await rig.Service.StartAsync(Pdf(holder, 300), CancellationToken.None)).Value;
        (await rig.Service.StartAsync(Pdf(holder, 300), CancellationToken.None)).Error.Code.ShouldBe("kyc.quota_exceeded");

        rig.Clock.Now = T0.AddMinutes(10);
        (await rig.Service.CompleteAsync(session.Document, CancellationToken.None)).Error.Code.ShouldBe("kyc.upload_expired");
        (await rig.Processor.ExpireStaleUploadsAsync(CancellationToken.None)).ShouldBe(1);
        (await rig.Processor.ExpireStaleUploadsAsync(CancellationToken.None)).ShouldBe(0);

        rig.Objects.HasUpload(session.Document.UploadId).ShouldBeFalse();
        (await rig.Store.GetAsync(session.Document.Id, CancellationToken.None))!.Status.ShouldBe(KycDocumentStatus.Expired);
        (await rig.Service.StartAsync(Pdf(holder, 300), CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_stale_upload_whose_object_was_already_joined_is_moved_to_pending_instead_of_expired()
    {
        var rig = new Rig { Options = KycDocumentOptions.Default with { UploadWindow = TimeSpan.FromMinutes(10) } };
        var session = (await rig.Service.StartAsync(Pdf(Guid.NewGuid(), 300), CancellationToken.None)).Value;
        rig.Objects.PutObject(session.Document.ObjectKey, PdfBytes(300));

        rig.Clock.Now = T0.AddMinutes(11);
        (await rig.Processor.ExpireStaleUploadsAsync(CancellationToken.None)).ShouldBe(0);

        (await rig.Store.GetAsync(session.Document.Id, CancellationToken.None))!.Status.ShouldBe(KycDocumentStatus.Pending);
    }

    [Fact]
    public async Task A_row_left_without_an_upload_by_a_crash_gets_one_on_the_retry_and_completing_it_early_reports_every_part()
    {
        var rig = new Rig();
        var holder = Guid.NewGuid();
        var request = Pdf(holder, 11 * MiB, "crash-key");
        var crashed = new KycDocument(Guid.NewGuid(), "t1", holder, "crash-key", "identity-front|application/pdf|11534336|rg frente.pdf", "identity-front",
            "rg frente.pdf", "application/pdf", 11 * MiB, 5 * MiB, 3, $"{KycDocuments.KeyPrefix}t1/{holder}/x", string.Empty, T0, T0.AddHours(24));
        await rig.Store.CreateAsync(crashed, 10, long.MaxValue, CancellationToken.None);

        (await rig.Service.CompleteAsync(crashed, CancellationToken.None)).Error.Message.ShouldContain(": 1,2,3.");
        var retried = (await rig.Service.StartAsync(request, CancellationToken.None)).Value;

        retried.Document.Id.ShouldBe(crashed.Id);
        retried.Document.UploadId.ShouldNotBeEmpty();
        retried.PendingParts.Count.ShouldBe(3);
        (await rig.Store.GetAsync(crashed.Id, CancellationToken.None))!.UploadId.ShouldBe(retried.Document.UploadId);
        (await rig.Store.AttachUploadAsync(crashed.Id, "another", CancellationToken.None)).ShouldBeFalse();
        rig.Objects.Started.ShouldBe(1);
    }

    [Fact]
    public async Task Expiring_an_upload_aborts_every_multipart_still_open_for_its_key_even_one_never_recorded()
    {
        var rig = new Rig { Options = KycDocumentOptions.Default with { UploadWindow = TimeSpan.FromMinutes(10) } };
        var session = (await rig.Service.StartAsync(Pdf(Guid.NewGuid(), 300), CancellationToken.None)).Value;
        var unrecorded = await rig.Objects.StartMultipartAsync(session.Document.ObjectKey, "application/pdf", CancellationToken.None);
        var elsewhere = await rig.Objects.StartMultipartAsync($"{KycDocuments.KeyPrefix}t1/{Guid.NewGuid()}/y", "application/pdf", CancellationToken.None);

        rig.Clock.Now = T0.AddMinutes(10);
        (await rig.Processor.ExpireStaleUploadsAsync(CancellationToken.None)).ShouldBe(1);

        rig.Objects.HasUpload(session.Document.UploadId).ShouldBeFalse();
        rig.Objects.HasUpload(unrecorded).ShouldBeFalse();
        rig.Objects.HasUpload(elsewhere).ShouldBeTrue();
    }

    [Theory]
    [InlineData("rg frente.pdf", "rg_frente.pdf")]
    [InlineData("comprovação\".png", "comprova__o_.png")]
    [InlineData("a;b=c.jpg", "a_b_c.jpg")]
    public void The_download_name_keeps_only_safe_ascii(string name, string safe)
    {
        KycDocuments.SafeFileName(name).ShouldBe(safe);
    }
}
