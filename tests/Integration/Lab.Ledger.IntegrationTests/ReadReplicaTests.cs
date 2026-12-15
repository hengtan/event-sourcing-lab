using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Auth;
using Lab.Ledger.Api;
using Lab.Ledger.Application;
using Lab.Ledger.Contracts;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit.Abstractions;

namespace Lab.Ledger.IntegrationTests;

/// <summary>
/// Real streaming replication between two Postgres containers. Replay on the replica is paused on purpose, so "the replica is behind"
/// is a fact the test controls rather than a race it hopes to win.
/// </summary>
public sealed class ReadReplicaTests(PostgresReplicaFixture db, ITestOutputHelper output) : IClassFixture<PostgresReplicaFixture>, IAsyncLifetime
{
    private static readonly AuthSettings Settings = new(new string('r', 48));
    private readonly string _tenant = "t" + Guid.NewGuid().ToString("N")[..8];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (PostgresReplicaFixture.DockerAvailable() && db.Replica is not null)
        {
            await db.ResumeReplayAsync();
        }
    }

    private Journal Fund(string reference, Guid customer, long amount) =>
        Books.FundWallet(reference, _tenant, customer, "GBP", amount, DateTimeOffset.UtcNow).Value;

    private ReplicaRoutedReads Reads(TimeSpan maxWait) =>
        new(new PostgresJournalStore(db.Primary), new PostgresJournalStore(db.Replica),
            new ReadYourWritesRouter(db.Positions(), new ReplicaReadOptions(maxWait, TimeSpan.FromMilliseconds(5)), TimeProvider.System));

    [RequiresDockerFact]
    public async Task Without_a_token_a_read_right_after_a_write_sees_the_replica_behind()
    {
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(_tenant, customer, "GBP");
        await db.PauseReplayAsync();

        (await new PostgresJournalStore(db.Primary).PostAsync(Fund("a", customer, 70_00), default)).Value.ShouldBe(PostOutcome.Posted);
        var routed = await Reads(TimeSpan.FromSeconds(2)).ReadAsync(null, (store, ct) => store.BalanceAsync(wallet, ct), default);

        routed.Route.Source.ShouldBe(ReadSource.Replica);
        routed.Route.Reason.ShouldBe(ReadReasons.Unpinned);
        routed.Value.ShouldBe(0, "the replica has not replayed the funding yet, so an unpinned read is stale");
        (await new PostgresJournalStore(db.Primary).BalanceAsync(wallet, default)).ShouldBe(70_00);
    }

    [RequiresDockerFact]
    public async Task With_the_commit_position_the_read_waits_for_the_replica_and_sees_the_write()
    {
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(_tenant, customer, "GBP");
        await db.PauseReplayAsync();
        await new PostgresJournalStore(db.Primary).PostAsync(Fund("a", customer, 70_00), default);
        var token = await db.Positions().PrimaryAsync(default);

        var read = Reads(TimeSpan.FromSeconds(10)).ReadAsync(token, (store, ct) => store.BalanceAsync(wallet, ct), default);
        await Task.Delay(300);
        read.IsCompleted.ShouldBeFalse("the replica is paused, so the read must still be waiting");
        await db.ResumeReplayAsync();
        var routed = await read;

        routed.Route.Source.ShouldBe(ReadSource.Replica);
        routed.Route.Reason.ShouldBe(ReadReasons.CaughtUp);
        routed.Route.Waited.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(300));
        routed.Value.ShouldBe(70_00);
    }

    [RequiresDockerFact]
    public async Task When_the_replica_stays_behind_the_pinned_read_falls_back_to_the_primary()
    {
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(_tenant, customer, "GBP");
        await db.PauseReplayAsync();
        await new PostgresJournalStore(db.Primary).PostAsync(Fund("a", customer, 70_00), default);
        var token = await db.Positions().PrimaryAsync(default);

        var routed = await Reads(TimeSpan.FromMilliseconds(200)).ReadAsync(token, (store, ct) => store.BalanceAsync(wallet, ct), default);

        routed.Route.Source.ShouldBe(ReadSource.Primary);
        routed.Route.Reason.ShouldBe(ReadReasons.ReplicaBehind);
        routed.Value.ShouldBe(70_00);
    }

    [RequiresDockerFact]
    public async Task A_frozen_replica_costs_a_pinned_read_no_more_than_the_wait()
    {
        var customer = Guid.NewGuid();
        var wallet = AccountCode.Wallet(_tenant, customer, "GBP");
        await new PostgresJournalStore(db.Primary).PostAsync(Fund("a", customer, 70_00), default);
        var token = await db.Positions().PrimaryAsync(default);

        await db.FreezeReplicaAsync();
        RoutedRead<long> routed;
        TimeSpan took;
        try
        {
            var started = Stopwatch.GetTimestamp();
            routed = await Reads(TimeSpan.FromMilliseconds(300)).ReadAsync(token, (store, ct) => store.BalanceAsync(wallet, ct), default);
            took = Stopwatch.GetElapsedTime(started);
        }
        finally
        {
            await db.ThawReplicaAsync();
        }

        output.WriteLine($"frozen replica: answered by {routed.Route.Source} in {took.TotalMilliseconds:F0} ms");
        routed.Route.Source.ShouldBe(ReadSource.Primary);
        routed.Route.Reason.ShouldBe(ReadReasons.ReplicaUnavailable);
        routed.Value.ShouldBe(70_00);
        took.ShouldBeLessThan(TimeSpan.FromSeconds(2), "a replica that hangs must not hold the read for the driver's own timeouts");
    }

    [RequiresDockerFact]
    public async Task The_lag_is_measured_in_wal_bytes_and_drains_once_replay_resumes()
    {
        var positions = db.Positions();
        await db.WaitForReplicaAsync(TimeSpan.FromSeconds(10));
        await db.PauseReplayAsync();
        for (var i = 0; i < 20; i++)
        {
            await new PostgresJournalStore(db.Primary).PostAsync(Fund($"lag-{i}", Guid.NewGuid(), 1_00), default);
        }

        var behind = await positions.LagAsync(default);
        await db.ResumeReplayAsync();
        await db.WaitForReplicaAsync(TimeSpan.FromSeconds(10));
        var drained = await positions.LagAsync(default);

        output.WriteLine($"paused: {behind.Bytes} bytes behind; resumed: {drained.Bytes} bytes behind");
        behind.Bytes.ShouldNotBeNull().ShouldBeGreaterThan(0);
        drained.Bytes.ShouldNotBeNull().ShouldBeLessThan(behind.Bytes!.Value);
    }

    [RequiresDockerFact]
    public async Task Under_normal_streaming_a_pinned_read_is_served_by_the_replica()
    {
        var reads = Reads(TimeSpan.FromSeconds(2));
        var positions = db.Positions();
        var waits = new List<double>();
        var replicaServed = 0;
        for (var i = 0; i < 30; i++)
        {
            var customer = Guid.NewGuid();
            await new PostgresJournalStore(db.Primary).PostAsync(Fund($"n-{i}", customer, 5_00), default);
            var token = await positions.PrimaryAsync(default);
            var started = Stopwatch.GetTimestamp();
            var routed = await reads.ReadAsync(token, (store, ct) => store.BalanceAsync(AccountCode.Wallet(_tenant, customer, "GBP"), ct), default);
            waits.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            routed.Value.ShouldBe(5_00);
            replicaServed += routed.Route.Source == ReadSource.Replica ? 1 : 0;
        }

        waits.Sort();
        output.WriteLine($"pinned read, 30 writes: p50 {waits[14]:F1} ms, max {waits[^1]:F1} ms, served by replica {replicaServed}/30");
        replicaServed.ShouldBe(30);
    }

    [RequiresDockerFact]
    public async Task Over_http_the_write_hands_out_a_position_and_the_read_honours_it()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseSetting("Auth:SigningKey", Settings.SigningKey)
            .UseSetting("Holds:ExpiryWorker", "false")
            .UseSetting("Postgres:ConnectionString", db.PrimaryConnection)
            .UseSetting("Postgres:ReplicaConnectionString", db.ReplicaConnection)
            .UseSetting("Postgres:ReplicaMaxWaitMilliseconds", "300"));
        using var client = factory.CreateClient();
        var customer = Guid.NewGuid();
        var reader = Token(customer.ToString(), LabRoles.Customer);
        var statement = $"/wallets/{customer}/GBP/statement";

        await db.PauseReplayAsync();
        var fund = await client.SendAsync(Req(HttpMethod.Post, "/wallets/fund", Token("bank", LabRoles.Service), new FundWalletRequest(customer, "GBP", 42_00), idempotent: true));
        fund.StatusCode.ShouldBe(HttpStatusCode.Created);
        var position = fund.Headers.GetValues(LedgerEndpoints.CommitPositionHeader).Single();
        WalPosition.TryParse(position, out _).ShouldBeTrue();

        var stale = await client.SendAsync(Req(HttpMethod.Get, statement, reader));
        var fallback = await client.SendAsync(Req(HttpMethod.Get, statement, reader, minPosition: position));
        await db.ResumeReplayAsync();
        await db.WaitForReplicaAsync(TimeSpan.FromSeconds(10));
        var fresh = await client.SendAsync(Req(HttpMethod.Get, statement, reader, minPosition: position));
        var garbage = await client.SendAsync(Req(HttpMethod.Get, statement, reader, minPosition: "not-a-position"));

        Source(stale).ShouldBe(("replica", ReadReasons.Unpinned));
        (await stale.Content.ReadFromJsonAsync<JournalsResponse>())!.BalanceMinor.ShouldBe(0);
        Source(fallback).ShouldBe(("primary", ReadReasons.ReplicaBehind));
        (await fallback.Content.ReadFromJsonAsync<JournalsResponse>())!.BalanceMinor.ShouldBe(42_00);
        Source(fresh).ShouldBe(("replica", ReadReasons.CaughtUp));
        var body = (await fresh.Content.ReadFromJsonAsync<JournalsResponse>())!;
        body.BalanceMinor.ShouldBe(42_00);
        body.Journals.Count.ShouldBe(1);
        garbage.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private static (string, string) Source(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (response.Headers.GetValues(LedgerEndpoints.ReadSourceHeader).Single(), response.Headers.GetValues(LedgerEndpoints.ReadReasonHeader).Single());
    }

    private static string Token(string subject, string role) =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, TimeSpan.FromMinutes(5), "uk").Value;

    private static HttpRequestMessage Req(HttpMethod method, string url, string token, object? body = null, bool idempotent = false, string? minPosition = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (idempotent)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        }

        if (minPosition is not null)
        {
            request.Headers.TryAddWithoutValidation(LedgerEndpoints.MinPositionHeader, minPosition);
        }

        return request;
    }
}
