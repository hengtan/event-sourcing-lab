using Lab.Accounts.Application;
using Lab.Accounts.Infrastructure;
using Npgsql;

namespace Lab.Accounts.IntegrationTests;

/// <summary>
/// The same contract run against the in-memory store and the Postgres store: concurrent starts never slip under the quota, concurrent
/// workers never take the same document twice, and a move from a status the row already left changes nothing.
/// </summary>
[Collection(KycInfrastructureGroup.Name)]
public sealed class KycDocumentStoreTests(KycInfrastructure infra)
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private async Task<IKycDocumentStore> StoreAsync(string kind) =>
        kind == "postgres" ? new PostgresKycDocumentStore(NpgsqlDataSource.Create(await infra.NewDatabaseAsync())) : new InMemoryKycDocumentStore();

    private static KycDocument Document(string tenant, Guid holder, string? key = null, long size = 100, string? uploadId = null) =>
        new(Guid.NewGuid(), tenant, holder, key ?? Guid.NewGuid().ToString(), $"selfie|image/png|{size}|a.png", "selfie", "a.png", "image/png", size,
            KycDocumentOptions.MinPartSize, 1, $"kyc-documents/{tenant}/{holder}/x", uploadId ?? "upload-" + Guid.NewGuid().ToString("N"), T0, T0.AddHours(1));

    [RequiresDockerTheory]
    [InlineData("memory")]
    [InlineData("postgres")]
    public async Task Twenty_concurrent_starts_against_a_quota_of_three_create_exactly_three(string kind)
    {
        var store = await StoreAsync(kind);
        var holder = Guid.NewGuid();

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => store.CreateAsync(Document("t1", holder), 3, long.MaxValue, CancellationToken.None))));

        results.Count(r => r.Outcome == KycCreateOutcome.Created).ShouldBe(3);
        results.Count(r => r.Outcome == KycCreateOutcome.QuotaExceeded).ShouldBe(17);
        (await store.CreateAsync(Document("t2", holder), 3, long.MaxValue, CancellationToken.None)).Outcome.ShouldBe(KycCreateOutcome.Created);
    }

    [RequiresDockerTheory]
    [InlineData("memory")]
    [InlineData("postgres")]
    public async Task Concurrent_starts_with_one_key_store_one_row_and_return_it_to_all(string kind)
    {
        var store = await StoreAsync(kind);
        var holder = Guid.NewGuid();

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => store.CreateAsync(Document("t1", holder, "one-key"), 10, long.MaxValue, CancellationToken.None))));

        results.Count(r => r.Outcome == KycCreateOutcome.Created).ShouldBe(1);
        results.Select(r => r.Document!.Id).Distinct().ShouldHaveSingleItem();
        (await store.FindByKeyAsync("t1", holder, "one-key", CancellationToken.None))!.Id.ShouldBe(results[0].Document!.Id);
        (await store.FindByKeyAsync("t2", holder, "one-key", CancellationToken.None)).ShouldBeNull();
    }

    [RequiresDockerTheory]
    [InlineData("memory")]
    [InlineData("postgres")]
    public async Task Concurrent_workers_claim_every_pending_document_exactly_once(string kind)
    {
        var store = await StoreAsync(kind);
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            var document = (await store.CreateAsync(Document("t1", Guid.NewGuid()), 10, long.MaxValue, CancellationToken.None)).Document!;
            (await store.MarkUploadedAsync(document.Id, T0.AddMilliseconds(i), CancellationToken.None)).ShouldBeTrue();
            (await store.MarkUploadedAsync(document.Id, T0, CancellationToken.None)).ShouldBeFalse();
            ids.Add(document.Id);
        }

        var claims = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => store.ClaimForScanAsync(T0, TimeSpan.FromMinutes(1), CancellationToken.None))));

        claims.Where(c => c is not null).Select(c => c!.Id).OrderBy(i => i).ShouldBe(ids.OrderBy(i => i));
        claims.Where(c => c is not null).ShouldAllBe(c => c!.Status == KycDocumentStatus.Scanning && c.ScanAttempts == 1);
    }

    [RequiresDockerTheory]
    [InlineData("memory")]
    [InlineData("postgres")]
    public async Task A_decision_needs_the_attempt_that_holds_the_lease_and_a_terminal_status_never_moves(string kind)
    {
        var store = await StoreAsync(kind);
        var document = (await store.CreateAsync(Document("t1", Guid.NewGuid()), 10, long.MaxValue, CancellationToken.None)).Document!;
        (await store.DecideAsync(document.Id, 0, KycDocumentStatus.Verified, null, null, T0, CancellationToken.None)).ShouldBeFalse();
        await store.MarkUploadedAsync(document.Id, T0, CancellationToken.None);

        var stalled = (await store.ClaimForScanAsync(T0, TimeSpan.FromSeconds(5), CancellationToken.None))!;
        (await store.ClaimForScanAsync(T0.AddSeconds(4), TimeSpan.FromSeconds(5), CancellationToken.None)).ShouldBeNull();
        var current = (await store.ClaimForScanAsync(T0.AddSeconds(6), TimeSpan.FromSeconds(5), CancellationToken.None))!;
        current.ScanAttempts.ShouldBe(stalled.ScanAttempts + 1);

        (await store.DecideAsync(document.Id, stalled.ScanAttempts, KycDocumentStatus.Rejected, "x", "x", T0, CancellationToken.None)).ShouldBeFalse();
        (await store.DecideAsync(document.Id, current.ScanAttempts, KycDocumentStatus.Verified, null, null, T0.AddSeconds(7), CancellationToken.None)).ShouldBeTrue();
        (await store.DecideAsync(document.Id, current.ScanAttempts, KycDocumentStatus.Rejected, "x", "x", T0, CancellationToken.None)).ShouldBeFalse();
        (await store.ReleaseAsync(document.Id, current.ScanAttempts, T0, CancellationToken.None)).ShouldBeFalse();
        (await store.ExpireAsync(document.Id, T0, CancellationToken.None)).ShouldBeFalse();
        (await store.ClaimForScanAsync(T0.AddHours(1), TimeSpan.FromSeconds(5), CancellationToken.None)).ShouldBeNull();

        var final = (await store.GetAsync(document.Id, CancellationToken.None))!;
        final.Status.ShouldBe(KycDocumentStatus.Verified);
        final.DecidedAt.ShouldBe(T0.AddSeconds(7));
        final.UploadedAt.ShouldBe(T0);
    }

    [RequiresDockerTheory]
    [InlineData("memory")]
    [InlineData("postgres")]
    public async Task Only_uploads_past_their_window_are_stale_and_an_expired_one_stops_counting_against_the_quota(string kind)
    {
        var store = await StoreAsync(kind);
        var holder = Guid.NewGuid();
        var old = (await store.CreateAsync(Document("t1", holder), 1, long.MaxValue, CancellationToken.None)).Document!;
        (await store.CreateAsync(Document("t1", holder), 1, long.MaxValue, CancellationToken.None)).Outcome.ShouldBe(KycCreateOutcome.QuotaExceeded);

        (await store.StaleUploadsAsync(T0.AddMinutes(59), 10, CancellationToken.None)).ShouldBeEmpty();
        (await store.StaleUploadsAsync(T0.AddHours(1), 10, CancellationToken.None)).ShouldHaveSingleItem().Id.ShouldBe(old.Id);
        (await store.ExpireAsync(old.Id, T0.AddHours(1), CancellationToken.None)).ShouldBeTrue();
        (await store.ExpireAsync(old.Id, T0.AddHours(1), CancellationToken.None)).ShouldBeFalse();
        (await store.MarkUploadedAsync(old.Id, T0, CancellationToken.None)).ShouldBeFalse();

        var next = await store.CreateAsync(Document("t1", holder), 1, long.MaxValue, CancellationToken.None);
        next.Outcome.ShouldBe(KycCreateOutcome.Created);
        next.Usage.ShouldBe(new KycUsage(1, 100));
    }

    [RequiresDockerTheory]
    [InlineData("memory")]
    [InlineData("postgres")]
    public async Task Of_ten_concurrent_attempts_to_attach_an_upload_to_a_row_without_one_exactly_one_wins(string kind)
    {
        var store = await StoreAsync(kind);
        var document = (await store.CreateAsync(Document("t1", Guid.NewGuid(), uploadId: string.Empty), 10, long.MaxValue, CancellationToken.None)).Document!;

        var won = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Task.Run(() => store.AttachUploadAsync(document.Id, $"upload-{i}", CancellationToken.None))));

        won.Count(w => w).ShouldBe(1);
        (await store.GetAsync(document.Id, CancellationToken.None))!.UploadId.ShouldBe($"upload-{Array.IndexOf(won, true)}");
    }
}
