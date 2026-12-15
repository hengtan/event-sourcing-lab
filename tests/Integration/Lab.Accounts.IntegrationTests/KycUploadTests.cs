using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Accounts.Infrastructure;
using Lab.Auth;
using Lab.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// The KYC upload end to end: the API on a test host, the parts sent straight to a real MinIO through the pre-signed URLs it hands out,
/// the rows in a real Postgres, and the scan worker running in the host. MinIO and Postgres come from Testcontainers.
/// </summary>
[Collection(KycInfrastructureGroup.Name)]
public sealed class KycUploadTests(KycInfrastructure infra)
{
    private const long MiB = 1024 * 1024;

    private static readonly AuthSettings Settings = new(new string('k', 48));

    private static readonly HttpClient Bucket = new();

    private sealed record Setup(string Bucket, string Database, string TenantA, string TenantB);

    private async Task<Setup> NewSetupAsync()
    {
        var id = Guid.NewGuid().ToString("N")[..10];
        return new Setup("kyc-test-" + id, await infra.NewDatabaseAsync(), "ka" + id, "kb" + id);
    }

    private WebApplicationFactory<Program> NewHost(Setup s, IDictionary<string, string>? kyc = null)
    {
        var settings = new Dictionary<string, string>
        {
            ["Kyc:PollMilliseconds"] = "100",
            ["Kyc:ScanLeaseSeconds"] = "2",
        };
        foreach (var (key, value) in kyc ?? new Dictionary<string, string>())
        {
            settings[key] = value;
        }

        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:SigningKey", Settings.SigningKey)
                .UseSetting("Kafka:BootstrapServers", string.Empty)
                .UseSetting("Exports:Worker:Enabled", "false")
                .UseSetting("ObjectStore:Endpoint", infra.MinioEndpoint)
                .UseSetting("ObjectStore:KycBucket", s.Bucket)
                .UseSetting("ObjectStore:AccessKey", infra.AccessKey)
                .UseSetting("ObjectStore:SecretKey", infra.SecretKey)
                .UseSetting("Kyc:ConnectionString", s.Database)
                .UseSetting($"Tenants:{s.TenantA}:Settings:Name", "Tenant A")
                .UseSetting($"Tenants:{s.TenantB}:Settings:Name", "Tenant B");
            foreach (var (key, value) in settings)
            {
                b.UseSetting(key, value);
            }
        });
    }

    private static string Token(Guid subject, string role, string tenant) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject.ToString(), role, TimeSpan.FromMinutes(10), tenant).Value;

    private static HttpRequestMessage Request(HttpMethod method, string url, string token, object? body = null, string? key = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (method == HttpMethod.Post && url == "/kyc-documents")
        {
            request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        }

        return request;
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(expected, text);
        return JsonSerializer.Deserialize<T>(text, JsonSerializerOptions.Web)!;
    }

    private static async Task<string> TitleAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString()!;

    private static byte[] Pdf(long size, string? marker = null)
    {
        var bytes = new byte[size];
        new Random(42).NextBytes(bytes);
        "%PDF-1.7\n"u8.CopyTo(bytes);
        if (marker is not null)
        {
            Encoding.ASCII.GetBytes(marker).CopyTo(bytes, 64);
        }

        return bytes;
    }

    private static StartKycUploadRequest Start(Guid holder, byte[] file, string contentType = "application/pdf", string kind = "proof-of-address") =>
        new(holder, kind, "comprovante.pdf", contentType, file.LongLength);

    private static async Task SendPartAsync(KycPendingPartResponse part, byte[] file, long partSize)
    {
        using var body = new ByteArrayContent(file, (int)((part.PartNumber - 1) * partSize), (int)part.Size);
        var response = await Bucket.PutAsync(part.Url, body);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Headers.ETag.ShouldNotBeNull();
    }

    private static async Task<KycDocumentResponse> SettledAsync(HttpClient client, Guid id, string token) =>
        await Eventually.AsyncValue(async () =>
        {
            var body = await ReadAsync<KycDocumentResponse>(await client.SendAsync(Request(HttpMethod.Get, $"/kyc-documents/{id}", token)), HttpStatusCode.OK);
            return body.Status is KycDocumentStatus.Verified or KycDocumentStatus.Rejected ? body : null;
        }, TimeSpan.FromSeconds(30));

    private AmazonS3Client S3() => new(new BasicAWSCredentials(infra.AccessKey, infra.SecretKey), new AmazonS3Config
    {
        ServiceURL = infra.MinioEndpoint, ForcePathStyle = true, AuthenticationRegion = "us-east-1", UseHttp = true,
    });

    [RequiresDockerFact]
    public async Task A_failed_upload_resumes_from_the_parts_already_stored_then_completes_is_verified_and_downloads_byte_for_byte()
    {
        var s = await NewSetupAsync();
        await using var host = NewHost(s);
        using var client = host.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder, LabRoles.Customer, s.TenantA);
        var file = Pdf((11 * MiB) + 123);

        var started = await client.SendAsync(Request(HttpMethod.Post, "/kyc-documents", token, Start(holder, file)));
        var raw = await started.Content.ReadAsStringAsync();
        var session = await ReadAsync<KycUploadResponse>(started, HttpStatusCode.Created);
        started.Headers.Location!.OriginalString.ShouldBe($"/kyc-documents/{session.DocumentId}");
        raw.ShouldNotContain(infra.SecretKey);
        session.PartCount.ShouldBe(3);
        session.PartSize.ShouldBe(5 * MiB);
        session.PendingParts.Select(p => p.Size).ShouldBe([5 * MiB, 5 * MiB, MiB + 123]);
        session.PendingParts.ShouldAllBe(p => p.Url.StartsWith(infra.MinioEndpoint + "/" + s.Bucket + "/kyc-documents/", StringComparison.Ordinal));

        await SendPartAsync(session.PendingParts[0], file, session.PartSize);
        await SendPartAsync(session.PendingParts[2], file, session.PartSize);

        var early = await client.SendAsync(Request(HttpMethod.Post, $"/kyc-documents/{session.DocumentId}/complete", token));
        early.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await TitleAsync(early)).ShouldBe("kyc.upload_incomplete");

        var resumed = await ReadAsync<KycUploadResponse>(
            await client.SendAsync(Request(HttpMethod.Get, $"/kyc-documents/{session.DocumentId}/upload", token)), HttpStatusCode.OK);
        resumed.UploadedParts.Select(p => p.PartNumber).ShouldBe([1, 3]);
        resumed.UploadedParts.ShouldAllBe(p => p.ETag.Length > 0);
        var missing = resumed.PendingParts.ShouldHaveSingleItem();
        missing.PartNumber.ShouldBe(2);
        await SendPartAsync(missing, file, resumed.PartSize);

        var completed = await ReadAsync<KycDocumentResponse>(
            await client.SendAsync(Request(HttpMethod.Post, $"/kyc-documents/{session.DocumentId}/complete", token)), HttpStatusCode.Accepted);
        completed.Status.ShouldBeOneOf(KycDocumentStatus.Pending, KycDocumentStatus.Scanning, KycDocumentStatus.Verified);
        var again = await ReadAsync<KycDocumentResponse>(
            await client.SendAsync(Request(HttpMethod.Post, $"/kyc-documents/{session.DocumentId}/complete", token)), HttpStatusCode.Accepted);
        again.DocumentId.ShouldBe(session.DocumentId);

        var verified = await SettledAsync(client, session.DocumentId, token);
        verified.Status.ShouldBe(KycDocumentStatus.Verified, verified.Rejection?.Message);
        verified.Rejection.ShouldBeNull();
        verified.DownloadExpiresAt!.Value.ShouldBeLessThanOrEqualTo(DateTimeOffset.UtcNow.AddSeconds(61));

        var download = await Bucket.GetAsync(verified.DownloadUrl);
        download.StatusCode.ShouldBe(HttpStatusCode.OK);
        download.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        download.Content.Headers.ContentDisposition!.FileName!.Trim('"').ShouldBe("comprovante.pdf");
        SHA256.HashData(await download.Content.ReadAsByteArrayAsync()).ShouldBe(SHA256.HashData(file));
    }

    [RequiresDockerFact]
    public async Task A_repeated_start_returns_the_same_document_and_a_key_reused_for_another_file_conflicts()
    {
        var s = await NewSetupAsync();
        await using var host = NewHost(s, new Dictionary<string, string> { ["Kyc:Worker:Enabled"] = "false" });
        using var client = host.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder, LabRoles.Customer, s.TenantA);
        var file = Pdf(1000);

        var first = await ReadAsync<KycUploadResponse>(
            await client.SendAsync(Request(HttpMethod.Post, "/kyc-documents", token, Start(holder, file), "same-key")), HttpStatusCode.Created);
        var second = await ReadAsync<KycUploadResponse>(
            await client.SendAsync(Request(HttpMethod.Post, "/kyc-documents", token, Start(holder, file), "same-key")), HttpStatusCode.Created);
        var reused = await client.SendAsync(Request(HttpMethod.Post, "/kyc-documents", token, Start(holder, Pdf(2000)), "same-key"));

        second.DocumentId.ShouldBe(first.DocumentId);
        reused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await TitleAsync(reused)).ShouldBe("kyc.idempotency_key_reused");

        using var s3 = S3();
        var uploads = await s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = s.Bucket });
        (uploads.MultipartUploads ?? []).Count.ShouldBe(1);
    }

    [RequiresDockerFact]
    public async Task Another_customer_and_another_tenant_get_404_while_staff_of_the_same_tenant_may_read()
    {
        var s = await NewSetupAsync();
        await using var host = NewHost(s);
        using var client = host.CreateClient();
        var holder = Guid.NewGuid();
        var owner = Token(holder, LabRoles.Customer, s.TenantA);
        var file = Pdf(2048);
        var session = await ReadAsync<KycUploadResponse>(
            await client.SendAsync(Request(HttpMethod.Post, "/kyc-documents", owner, Start(holder, file))), HttpStatusCode.Created);
        await SendPartAsync(session.PendingParts.Single(), file, session.PartSize);
        await client.SendAsync(Request(HttpMethod.Post, $"/kyc-documents/{session.DocumentId}/complete", owner));
        await SettledAsync(client, session.DocumentId, owner);

        var stranger = Token(Guid.NewGuid(), LabRoles.Customer, s.TenantA);
        var sameHolderOtherTenant = Token(holder, LabRoles.Customer, s.TenantB);
        var otherTenantStaff = Token(Guid.NewGuid(), LabRoles.Operator, s.TenantB);
        foreach (var token in new[] { stranger, sameHolderOtherTenant, otherTenantStaff })
        {
            foreach (var (method, url) in new[]
            {
                (HttpMethod.Get, $"/kyc-documents/{session.DocumentId}"),
                (HttpMethod.Get, $"/kyc-documents/{session.DocumentId}/upload"),
                (HttpMethod.Post, $"/kyc-documents/{session.DocumentId}/complete"),
                (HttpMethod.Get, $"/kyc-documents/{Guid.NewGuid()}"),
            })
            {
                var response = await client.SendAsync(Request(method, url, token));
                response.StatusCode.ShouldBe(HttpStatusCode.NotFound, $"{method} {url}");
                (await TitleAsync(response)).ShouldBe("kyc.not_found");
            }
        }

        var forOther = await client.SendAsync(Request(HttpMethod.Post, "/kyc-documents", stranger, Start(holder, file)));
        forOther.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var staff = Token(Guid.NewGuid(), LabRoles.Operator, s.TenantA);
        var seen = await ReadAsync<KycDocumentResponse>(await client.SendAsync(Request(HttpMethod.Get, $"/kyc-documents/{session.DocumentId}", staff)), HttpStatusCode.OK);
        seen.Status.ShouldBe(KycDocumentStatus.Verified);
        seen.DownloadUrl.ShouldNotBeNull();
        (await client.SendAsync(Request(HttpMethod.Get, $"/kyc-documents/{session.DocumentId}/upload", staff))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [RequiresDockerFact]
    public async Task A_file_that_lies_about_its_type_and_one_with_the_test_virus_are_rejected_without_a_download_url()
    {
        var s = await NewSetupAsync();
        await using var host = NewHost(s);
        using var client = host.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder, LabRoles.Customer, s.TenantA);

        async Task<KycDocumentResponse> UploadAsync(byte[] file, string contentType)
        {
            var session = await ReadAsync<KycUploadResponse>(
                await client.SendAsync(Request(HttpMethod.Post, "/kyc-documents", token, Start(holder, file, contentType))), HttpStatusCode.Created);
            await SendPartAsync(session.PendingParts.Single(), file, session.PartSize);
            await ReadAsync<KycDocumentResponse>(
                await client.SendAsync(Request(HttpMethod.Post, $"/kyc-documents/{session.DocumentId}/complete", token)), HttpStatusCode.Accepted);
            return await SettledAsync(client, session.DocumentId, token);
        }

        var mismatch = await UploadAsync(Pdf(4096), "image/jpeg");
        var infected = await UploadAsync(Pdf(4096, FakeKycDocumentScanner.EicarSignature), "application/pdf");

        mismatch.Status.ShouldBe(KycDocumentStatus.Rejected);
        mismatch.Rejection!.Code.ShouldBe("kyc.content_mismatch");
        mismatch.DownloadUrl.ShouldBeNull();
        infected.Status.ShouldBe(KycDocumentStatus.Rejected);
        infected.Rejection!.Code.ShouldBe("kyc.malware_detected");
        infected.DownloadUrl.ShouldBeNull();

        var objects = host.Services.GetRequiredService<IKycObjectStore>();
        foreach (var rejected in new[] { mismatch, infected })
        {
            (await objects.SizeAsync($"{KycDocuments.KeyPrefix}{s.TenantA}/{holder}/{rejected.DocumentId}", CancellationToken.None))
                .ShouldBeNull("a rejected document gives its quota back, so its bytes leave the bucket");
        }
    }

    [RequiresDockerFact]
    public async Task A_part_url_only_accepts_a_body_of_the_planned_size()
    {
        var s = await NewSetupAsync();
        await using var host = NewHost(s, new Dictionary<string, string> { ["Kyc:Worker:Enabled"] = "false" });
        using var client = host.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder, LabRoles.Customer, s.TenantA);
        var file = Pdf(6 * MiB);
        var session = await ReadAsync<KycUploadResponse>(
            await client.SendAsync(Request(HttpMethod.Post, "/kyc-documents", token, Start(holder, file))), HttpStatusCode.Created);
        var first = session.PendingParts[0];

        using (var larger = new ByteArrayContent(new byte[first.Size + 1]))
        {
            var refused = await Bucket.PutAsync(first.Url, larger);
            refused.IsSuccessStatusCode.ShouldBeFalse(await refused.Content.ReadAsStringAsync());
        }

        using (var smaller = new ByteArrayContent(new byte[first.Size - 1]))
        {
            (await Bucket.PutAsync(first.Url, smaller)).IsSuccessStatusCode.ShouldBeFalse();
        }

        var resumed = await ReadAsync<KycUploadResponse>(
            await client.SendAsync(Request(HttpMethod.Get, $"/kyc-documents/{session.DocumentId}/upload", token)), HttpStatusCode.OK);
        resumed.UploadedParts.ShouldBeEmpty();
        await SendPartAsync(first, file, session.PartSize);
    }

    [RequiresDockerFact]
    public async Task Limits_and_the_per_customer_quota_answer_before_any_byte_is_stored()
    {
        var s = await NewSetupAsync();
        await using var host = NewHost(s, new Dictionary<string, string>
        {
            ["Kyc:Worker:Enabled"] = "false",
            ["Kyc:MaxBytes"] = (6 * MiB).ToString(CultureInfo.InvariantCulture),
            ["Kyc:MaxDocumentsPerCustomer"] = "2",
        });
        using var client = host.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder, LabRoles.Customer, s.TenantA);

        var tooBig = await client.SendAsync(Request(HttpMethod.Post, "/kyc-documents", token, new StartKycUploadRequest(holder, "selfie", "a.png", "image/png", (6 * MiB) + 1)));
        var wrongType = await client.SendAsync(Request(HttpMethod.Post, "/kyc-documents", token, new StartKycUploadRequest(holder, "selfie", "a.gif", "image/gif", 10)));
        tooBig.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await TitleAsync(tooBig)).ShouldBe("kyc.too_large");
        (await TitleAsync(wrongType)).ShouldBe("kyc.unsupported_content_type");

        for (var i = 0; i < 2; i++)
        {
            (await client.SendAsync(Request(HttpMethod.Post, "/kyc-documents", token, Start(holder, Pdf(100))))).StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        var over = await client.SendAsync(Request(HttpMethod.Post, "/kyc-documents", token, Start(holder, Pdf(100))));
        over.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await TitleAsync(over)).ShouldBe("kyc.quota_exceeded");

        using var s3 = S3();
        var uploads = await s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = s.Bucket });
        (uploads.MultipartUploads ?? []).Count.ShouldBe(2, "the refused start never opens an upload");
    }

    [RequiresDockerFact]
    public async Task A_download_url_stops_working_after_its_ttl_and_a_new_read_hands_out_a_fresh_one()
    {
        var s = await NewSetupAsync();
        await using var host = NewHost(s, new Dictionary<string, string> { ["Kyc:DownloadUrlTtlSeconds"] = "2" });
        using var client = host.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder, LabRoles.Customer, s.TenantA);
        var file = Pdf(1024);
        var session = await ReadAsync<KycUploadResponse>(
            await client.SendAsync(Request(HttpMethod.Post, "/kyc-documents", token, Start(holder, file))), HttpStatusCode.Created);
        await SendPartAsync(session.PendingParts.Single(), file, session.PartSize);
        await client.SendAsync(Request(HttpMethod.Post, $"/kyc-documents/{session.DocumentId}/complete", token));
        var verified = await SettledAsync(client, session.DocumentId, token);
        (await Bucket.GetAsync(verified.DownloadUrl)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await Task.Delay(TimeSpan.FromSeconds(4));
        (await Bucket.GetAsync(verified.DownloadUrl)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var fresh = await SettledAsync(client, session.DocumentId, token);
        fresh.DownloadUrl.ShouldNotBe(verified.DownloadUrl);
        (await Bucket.GetAsync(fresh.DownloadUrl)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [RequiresDockerFact]
    public async Task An_upload_left_open_past_its_window_is_aborted_in_the_bucket_and_expired_and_a_part_url_cannot_revive_it()
    {
        var s = await NewSetupAsync();
        await using var host = NewHost(s, new Dictionary<string, string> { ["Kyc:UploadWindowSeconds"] = "2" });
        using var client = host.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder, LabRoles.Customer, s.TenantA);
        var file = Pdf(512);
        var session = await ReadAsync<KycUploadResponse>(
            await client.SendAsync(Request(HttpMethod.Post, "/kyc-documents", token, Start(holder, file))), HttpStatusCode.Created);

        var expired = await Eventually.AsyncValue(async () =>
        {
            var body = await ReadAsync<KycDocumentResponse>(
                await client.SendAsync(Request(HttpMethod.Get, $"/kyc-documents/{session.DocumentId}", token)), HttpStatusCode.OK);
            return body.Status == KycDocumentStatus.Expired ? body : null;
        }, TimeSpan.FromSeconds(30));
        expired.DecidedAt.ShouldNotBeNull();

        using var body = new ByteArrayContent(file);
        (await Bucket.PutAsync(session.PendingParts.Single().Url, body)).StatusCode.ShouldBeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
        session.PendingParts.Single().UrlExpiresAt.ShouldBeLessThanOrEqualTo(session.UploadExpiresAt);
        var late = await client.SendAsync(Request(HttpMethod.Post, $"/kyc-documents/{session.DocumentId}/complete", token));
        late.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await TitleAsync(late)).ShouldBe("kyc.upload_expired");

        using var s3 = S3();
        var uploads = await s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = s.Bucket });
        (uploads.MultipartUploads ?? []).ShouldBeEmpty();
    }

    [RequiresDockerFact]
    public async Task A_start_that_died_after_opening_the_upload_but_before_recording_it_leaves_nothing_behind_once_the_row_expires()
    {
        var s = await NewSetupAsync();
        await using var host = NewHost(s, new Dictionary<string, string> { ["Kyc:UploadWindowSeconds"] = "2" });
        using var client = host.CreateClient();
        var holder = Guid.NewGuid();
        var token = Token(holder, LabRoles.Customer, s.TenantA);
        var objects = host.Services.GetRequiredService<IKycObjectStore>();
        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var id = Guid.NewGuid();
        var key = $"{KycDocuments.KeyPrefix}{s.TenantA}/{holder}/{id}";
        await host.Services.GetRequiredService<IKycDocumentStore>().CreateAsync(
            new KycDocument(id, s.TenantA, holder, "died", "selfie|image/png|10|a.png", "selfie", "a.png", "image/png", 10, 5 * MiB, 1, key, string.Empty,
                now, now.AddSeconds(2)),
            10, long.MaxValue, CancellationToken.None);
        await objects.PrepareAsync(CancellationToken.None);
        var unrecorded = await objects.StartMultipartAsync(key, "image/png", CancellationToken.None);
        (await objects.ListOpenUploadsAsync(key, CancellationToken.None)).ShouldHaveSingleItem().UploadId.ShouldBe(unrecorded);

        await Eventually.AsyncValue(async () =>
        {
            var body = await ReadAsync<KycDocumentResponse>(await client.SendAsync(Request(HttpMethod.Get, $"/kyc-documents/{id}", token)), HttpStatusCode.OK);
            return body.Status == KycDocumentStatus.Expired ? body : null;
        }, TimeSpan.FromSeconds(30));

        (await objects.ListOpenUploadsAsync(key, CancellationToken.None)).ShouldBeEmpty();
        (await objects.ListPartsAsync(key, unrecorded, CancellationToken.None)).ShouldBeNull();
    }

    [RequiresDockerFact]
    public async Task A_document_claimed_by_a_worker_that_died_is_scanned_by_the_next_host_after_the_lease()
    {
        var s = await NewSetupAsync();
        var holder = Guid.NewGuid();
        var token = Token(holder, LabRoles.Customer, s.TenantA);
        Guid id;
        await using (var first = NewHost(s, new Dictionary<string, string> { ["Kyc:Worker:Enabled"] = "false" }))
        {
            using var client = first.CreateClient();
            var file = Pdf(700);
            var session = await ReadAsync<KycUploadResponse>(
                await client.SendAsync(Request(HttpMethod.Post, "/kyc-documents", token, Start(holder, file))), HttpStatusCode.Created);
            id = session.DocumentId;
            await first.Services.GetRequiredService<IKycObjectStore>().PrepareAsync(CancellationToken.None);
            await SendPartAsync(session.PendingParts.Single(), file, session.PartSize);
            await ReadAsync<KycDocumentResponse>(await client.SendAsync(Request(HttpMethod.Post, $"/kyc-documents/{id}/complete", token)), HttpStatusCode.Accepted);

            var claimed = await first.Services.GetRequiredService<IKycDocumentStore>().ClaimForScanAsync(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(2), CancellationToken.None);
            claimed!.Id.ShouldBe(id);
            (await ReadAsync<KycDocumentResponse>(await client.SendAsync(Request(HttpMethod.Get, $"/kyc-documents/{id}", token)), HttpStatusCode.OK))
                .Status.ShouldBe(KycDocumentStatus.Scanning);
        }

        await using var second = NewHost(s);
        using var next = second.CreateClient();
        var settled = await SettledAsync(next, id, token);
        settled.Status.ShouldBe(KycDocumentStatus.Verified);
        var row = await second.Services.GetRequiredService<IKycDocumentStore>().GetAsync(id, CancellationToken.None);
        row!.ScanAttempts.ShouldBe(2);
    }
}
