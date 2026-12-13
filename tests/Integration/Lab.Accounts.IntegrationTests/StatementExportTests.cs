using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Accounts.Infrastructure;
using Lab.Auth;
using Lab.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// Statement exports over EventStoreDB, MongoDB and MinIO for real. Each test gets its own database, its own bucket and its own tenants.
/// MinIO credentials come from MINIO_ROOT_USER and MINIO_ROOT_PASSWORD, falling back to the local placeholders of .env.example.
/// </summary>
public sealed class StatementExportTests
{
    private const string MinioEndpoint = "http://localhost:9000";

    private static readonly AuthSettings Settings = new(new string('s', 48));

    private static readonly string AccessKey = Environment.GetEnvironmentVariable("MINIO_ROOT_USER") is { Length: > 0 } user ? user : "lab-minio";

    private static readonly string SecretKey = Environment.GetEnvironmentVariable("MINIO_ROOT_PASSWORD") is { Length: > 0 } pass ? pass : "lab-minio-dev";

    private static readonly HttpClient Download = new();

    private sealed record Setup(string Database, string Bucket, string TenantA, string TenantB);

    private static Setup NewSetup()
    {
        var id = Guid.NewGuid().ToString("N")[..10];
        return new Setup("lab_test_" + id, "lab-test-" + id, "ta" + id, "tb" + id);
    }

    private static WebApplicationFactory<Program> NewHost(Setup s, bool worker = true, int urlTtlSeconds = 300, int maxRows = 10_000, int leaseSeconds = 120) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Auth:SigningKey", Settings.SigningKey)
            .UseSetting("EventStore:Provider", "EventStoreDb")
            .UseSetting("EventStore:ConnectionString", RequiresInfraFactAttribute.EventStoreConnection)
            .UseSetting("Mongo:ConnectionString", RequiresInfraFactAttribute.MongoConnection)
            .UseSetting("Mongo:Database", s.Database)
            .UseSetting("Kafka:BootstrapServers", string.Empty)
            .UseSetting("ObjectStore:Endpoint", MinioEndpoint)
            .UseSetting("ObjectStore:Bucket", s.Bucket)
            .UseSetting("ObjectStore:AccessKey", AccessKey)
            .UseSetting("ObjectStore:SecretKey", SecretKey)
            .UseSetting("Exports:Worker:Enabled", worker ? "true" : "false")
            .UseSetting("Exports:PollMilliseconds", "100")
            .UseSetting("Exports:UrlTtlSeconds", urlTtlSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .UseSetting("Exports:MaxRows", maxRows.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .UseSetting("Exports:LeaseSeconds", leaseSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .UseSetting("Exports:RetentionDays", "3")
            .UseSetting($"Tenants:{s.TenantA}:Settings:Name", "Tenant A")
            .UseSetting($"Tenants:{s.TenantB}:Settings:Name", "Tenant B"));

    private static string Customer(Guid holder, string tenant) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(holder.ToString(), LabRoles.Customer, TimeSpan.FromMinutes(10), tenant).Value;

    private static HttpRequestMessage Request(HttpMethod method, string url, string token, object? body = null, string? key = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (method == HttpMethod.Post)
        {
            request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        }

        return request;
    }

    private static async Task<AccountResponse> WriteAsync(HttpClient client, string url, string token, object body)
    {
        var response = await client.SendAsync(Request(HttpMethod.Post, url, token, body));
        response.IsSuccessStatusCode.ShouldBeTrue($"{url} answered {(int)response.StatusCode}");
        return (await response.Content.ReadFromJsonAsync<AccountResponse>())!;
    }

    private static async Task<(Guid Holder, string Token, AccountResponse Account)> CustomerWithAccountAsync(HttpClient client, string tenant)
    {
        var holder = Guid.NewGuid();
        var token = Customer(holder, tenant);
        var account = await WriteAsync(client, "/accounts", token, new OpenAccountRequest(holder, "BRL"));
        return (holder, token, account);
    }

    private static CreateStatementExportRequest LastMonth(string? format = "csv") =>
        new(DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(1), format);

    private static Task<HttpResponseMessage> PostExportAsync(HttpClient client, Guid account, string token, CreateStatementExportRequest body, string? key = null) =>
        client.SendAsync(Request(HttpMethod.Post, $"/accounts/{account}/statement-exports", token, body, key));

    private static Task<HttpResponseMessage> GetExportAsync(HttpClient client, Guid export, string token) =>
        client.SendAsync(Request(HttpMethod.Get, $"/statement-exports/{export}", token));

    private static async Task<StatementExportResponse> ReadyAsync(HttpClient client, Guid export, string token) =>
        await Eventually.AsyncValue(async () =>
        {
            var response = await GetExportAsync(client, export, token);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            var body = (await response.Content.ReadFromJsonAsync<StatementExportResponse>())!;
            body.Status.ShouldNotBe(StatementExportStatus.Failed, body.Error?.Message);
            return body.Status == StatementExportStatus.Ready ? body : null;
        }, TimeSpan.FromSeconds(30));

    private static async Task<string> TitleAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString()!;

    private static AmazonS3Client S3() => new(new BasicAWSCredentials(AccessKey, SecretKey), new AmazonS3Config
    {
        ServiceURL = MinioEndpoint, ForcePathStyle = true, AuthenticationRegion = "us-east-1", UseHttp = true,
    });

    private static async Task CleanUpAsync(Setup s)
    {
        await new MongoClient(RequiresInfraFactAttribute.MongoConnection).DropDatabaseAsync(s.Database);
        using var s3 = S3();
        try
        {
            var objects = await s3.ListObjectsV2Async(new Amazon.S3.Model.ListObjectsV2Request { BucketName = s.Bucket });
            foreach (var o in objects.S3Objects ?? [])
            {
                await s3.DeleteObjectAsync(s.Bucket, o.Key);
            }

            await s3.DeleteBucketAsync(s.Bucket);
        }
        catch (AmazonS3Exception)
        {
        }
    }

    [RequiresInfraFact(2113, 27017, 9000)]
    public async Task An_export_is_accepted_built_by_the_worker_and_downloaded_from_a_pre_signed_url()
    {
        var s = NewSetup();
        await using var host = NewHost(s);
        using var client = host.CreateClient();
        var (_, token, account) = await CustomerWithAccountAsync(client, s.TenantA);
        await WriteAsync(client, $"/accounts/{account.AccountId}/deposits", token, new MoneyRequest(150m, "=HYPERLINK(\"http://evil\",\"pay\")"));
        await WriteAsync(client, $"/accounts/{account.AccountId}/card-purchases", token, new CardPurchaseRequest(25.5m, "@SUM(1+1)", "lunch, office"));
        await WriteAsync(client, $"/accounts/{account.AccountId}/withdrawals", token, new MoneyRequest(0.05m));

        var key = Guid.NewGuid().ToString();
        var range = LastMonth();
        var accepted = await PostExportAsync(client, account.AccountId, token, range, key);
        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var job = (await accepted.Content.ReadFromJsonAsync<StatementExportResponse>())!;
        accepted.Headers.Location!.OriginalString.ShouldBe($"/statement-exports/{job.ExportId}");
        job.Status.ShouldBeOneOf(StatementExportStatus.Pending, StatementExportStatus.Running, StatementExportStatus.Ready);
        job.DownloadUrl.ShouldBeNull();

        var again = await PostExportAsync(client, account.AccountId, token, range, key);
        again.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await again.Content.ReadFromJsonAsync<StatementExportResponse>())!.ExportId.ShouldBe(job.ExportId);
        var reused = await PostExportAsync(client, account.AccountId, token, new CreateStatementExportRequest(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow), key);
        reused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await TitleAsync(reused)).ShouldBe("export.idempotency_key_reused");

        var ready = await ReadyAsync(client, job.ExportId, token);
        ready.Rows.ShouldBe(4);
        ready.ExpiresAt.ShouldBe(ready.ReadyAt!.Value.AddDays(3));
        ready.DownloadExpiresAt!.Value.ShouldBeLessThanOrEqualTo(DateTimeOffset.UtcNow.AddSeconds(301));

        var file = await Download.GetAsync(ready.DownloadUrl);
        file.StatusCode.ShouldBe(HttpStatusCode.OK);
        file.Content.Headers.ContentDisposition!.FileName!.Trim('"').ShouldStartWith($"statement-{account.AccountId}-");
        var lines = Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(5);
        lines[0].ShouldBe(string.Join(',', StatementCsv.Header));
        lines[1].ShouldEndWith(",account-opened,AccountOpened,,,,0.00,0.00,BRL");
        lines[2].ShouldContain(",\"'=HYPERLINK(\"\"http://evil\"\",\"\"pay\"\")\",,,150.00,150.00,BRL");
        lines[3].ShouldContain(",\"lunch, office\",'@SUM(1+1),,-25.50,124.50,BRL");
        lines[4].ShouldEndWith(",-0.05,124.45,BRL");

        using var s3 = S3();
        var lifecycle = await s3.GetLifecycleConfigurationAsync(s.Bucket);
        var rule = lifecycle.Configuration.Rules.ShouldHaveSingleItem();
        rule.Id.ShouldBe(S3ExportObjectStore.LifecycleRuleId);
        rule.Expiration.Days.ShouldBe(3);
        await CleanUpAsync(s);
    }

    [RequiresInfraFact(2113, 27017, 9000)]
    public async Task A_pre_signed_url_stops_working_after_its_ttl_and_a_new_read_hands_out_a_fresh_one()
    {
        var s = NewSetup();
        await using var host = NewHost(s, urlTtlSeconds: 2);
        using var client = host.CreateClient();
        var (_, token, account) = await CustomerWithAccountAsync(client, s.TenantA);
        await WriteAsync(client, $"/accounts/{account.AccountId}/deposits", token, new MoneyRequest(10m));
        var job = (await (await PostExportAsync(client, account.AccountId, token, LastMonth())).Content.ReadFromJsonAsync<StatementExportResponse>())!;

        var ready = await ReadyAsync(client, job.ExportId, token);
        (await Download.GetAsync(ready.DownloadUrl)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await Task.Delay(TimeSpan.FromSeconds(4));
        var expired = await Download.GetAsync(ready.DownloadUrl);
        expired.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await expired.Content.ReadAsStringAsync()).ShouldContain("expired", Case.Insensitive);

        var fresh = await ReadyAsync(client, job.ExportId, token);
        fresh.DownloadUrl.ShouldNotBe(ready.DownloadUrl);
        (await Download.GetAsync(fresh.DownloadUrl)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await CleanUpAsync(s);
    }

    [RequiresInfraFact(2113, 27017, 9000)]
    public async Task A_job_accepted_before_a_restart_and_one_claimed_by_a_worker_that_died_both_finish_on_the_next_host()
    {
        var s = NewSetup();
        Guid account;
        string token;
        Guid pending;
        Guid orphaned;
        await using (var first = NewHost(s, worker: false, leaseSeconds: 2))
        {
            using var client = first.CreateClient();
            (_, token, var opened) = await CustomerWithAccountAsync(client, s.TenantA);
            account = opened.AccountId;
            await WriteAsync(client, $"/accounts/{account}/deposits", token, new MoneyRequest(42m, "before the restart"));

            var one = (await (await PostExportAsync(client, account, token, LastMonth())).Content.ReadFromJsonAsync<StatementExportResponse>())!.ExportId;
            var two = (await (await PostExportAsync(client, account, token, LastMonth())).Content.ReadFromJsonAsync<StatementExportResponse>())!.ExportId;

            var store = first.Services.GetRequiredService<IStatementExportStore>();
            var objects = first.Services.GetRequiredService<IExportObjectStore>();
            await objects.PrepareAsync(3, CancellationToken.None);
            var claimed = await store.ClaimAsync(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(2), 5, CancellationToken.None);
            claimed.ShouldNotBeNull();
            orphaned = claimed.Id;
            pending = orphaned == one ? two : one;
            await objects.PutAsync(StatementExports.ObjectKeyOf(claimed), Encoding.UTF8.GetBytes("half a fi"), "text/csv", CancellationToken.None);

            var status = (await (await GetExportAsync(client, pending, token)).Content.ReadFromJsonAsync<StatementExportResponse>())!;
            status.Status.ShouldBe(StatementExportStatus.Pending, "no worker runs on this host");
        }

        await using var second = NewHost(s, worker: true, leaseSeconds: 2);
        using var next = second.CreateClient();

        var resumed = await ReadyAsync(next, pending, token);
        resumed.Attempts.ShouldBe(1);
        var recovered = await ReadyAsync(next, orphaned, token);
        recovered.Attempts.ShouldBe(2, "the dead worker's attempt counts, and the lease had to expire before the job was taken again");

        foreach (var ready in new[] { resumed, recovered })
        {
            var csv = await Download.GetStringAsync(ready.DownloadUrl);
            csv.ShouldStartWith(string.Join(',', StatementCsv.Header) + "\r\n");
            csv.ShouldContain(",before the restart,,,42.00,42.00,BRL\r\n");
        }

        await CleanUpAsync(s);
    }

    [RequiresInfraFact(2113, 27017, 9000)]
    public async Task Another_tenant_and_another_customer_get_404_for_the_account_and_for_the_export()
    {
        var s = NewSetup();
        await using var host = NewHost(s);
        using var client = host.CreateClient();
        var (_, owner, account) = await CustomerWithAccountAsync(client, s.TenantA);
        var job = (await (await PostExportAsync(client, account.AccountId, owner, LastMonth())).Content.ReadFromJsonAsync<StatementExportResponse>())!;
        var sameTenant = Customer(Guid.NewGuid(), s.TenantA);
        var otherTenant = Customer(Guid.NewGuid(), s.TenantB);

        foreach (var stranger in new[] { sameTenant, otherTenant })
        {
            var post = await PostExportAsync(client, account.AccountId, stranger, LastMonth());
            post.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await TitleAsync(post)).ShouldBe("aggregate.not_found");

            var get = await GetExportAsync(client, job.ExportId, stranger);
            get.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await TitleAsync(get)).ShouldBe("export.not_found");
        }

        var unknown = await GetExportAsync(client, Guid.NewGuid(), owner);
        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await TitleAsync(unknown)).ShouldBe("export.not_found");
        (await GetExportAsync(client, job.ExportId, owner)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await CleanUpAsync(s);
    }

    [RequiresInfraFact(2113, 27017, 9000)]
    public async Task A_range_over_the_row_limit_a_bad_format_and_a_missing_key_are_refused_with_clear_errors()
    {
        var s = NewSetup();
        await using var host = NewHost(s, maxRows: 2);
        using var client = host.CreateClient();
        var (_, token, account) = await CustomerWithAccountAsync(client, s.TenantA);
        var last = account;
        for (var i = 1; i <= 3; i++)
        {
            last = await WriteAsync(client, $"/accounts/{account.AccountId}/deposits", token, new MoneyRequest(i));
        }

        await Eventually.AsyncValue(async () =>
        {
            var read = Request(HttpMethod.Get, $"/accounts/{account.AccountId}/statement", token);
            read.Headers.Add("X-Min-Revision", last.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var response = await client.SendAsync(read);
            return response.StatusCode == HttpStatusCode.OK ? response : null;
        }, TimeSpan.FromSeconds(30));

        var tooMany = await PostExportAsync(client, account.AccountId, token, LastMonth());
        tooMany.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await TitleAsync(tooMany)).ShouldBe("export.too_many_rows");

        var pdf = await PostExportAsync(client, account.AccountId, token, LastMonth("pdf"));
        pdf.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await TitleAsync(pdf)).ShouldBe("export.unsupported_format");

        var noKey = new HttpRequestMessage(HttpMethod.Post, $"/accounts/{account.AccountId}/statement-exports") { Content = JsonContent.Create(LastMonth()) };
        noKey.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        (await client.SendAsync(noKey)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await CleanUpAsync(s);
    }
}
