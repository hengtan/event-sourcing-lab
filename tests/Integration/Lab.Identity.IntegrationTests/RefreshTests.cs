using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lab.Identity.Contracts;
using Lab.TestSupport;
using MongoDB.Bson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;

namespace Lab.Identity.IntegrationTests;

[Collection(RefreshCounterRunsAlone.Name)]
public sealed class RefreshTests
{
    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";

    private static async Task<(string Email, SessionResponse Session)> SignedUpAsync(HttpClient identity)
    {
        var email = NewEmail();
        await Harness.RegisterConfirmedAsync(identity, email);
        return (email, await Harness.LoginAsync(identity, email));
    }

    private static Task<HttpResponseMessage> Me(HttpClient identity, string token) =>
        identity.SendAsync(Harness.Authed(HttpMethod.Get, "/me", token));

    private static async Task<(HttpStatusCode Status, string Title, string? Detail, string? Type, string? MediaType, bool HasCookie)> ProblemOf(HttpResponseMessage response)
    {
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        return (response.StatusCode, body["title"]!.GetValue<string>(), body["detail"]?.GetValue<string>(), body["type"]?.GetValue<string>(), response.Content.Headers.ContentType?.MediaType, response.Headers.Contains("Set-Cookie"));
    }

    private static async Task<HttpResponseMessage> LogoutAsync(HttpClient identity, string accessToken, string? refreshToken)
    {
        var request = Harness.Authed(HttpMethod.Delete, "/sessions/current", accessToken);
        if (refreshToken is not null)
        {
            request.Content = JsonContent.Create(new LogoutRequest(refreshToken));
        }

        return await identity.SendAsync(request);
    }

    [Fact]
    public async Task A_login_returns_the_refresh_token_next_to_a_five_minute_access_token()
    {
        using var factory = Harness.IdentityFactory();
        using var identity = factory.CreateClient();

        var (_, session) = await SignedUpAsync(identity);

        session.ExpiresInSeconds.ShouldBe(300);
        session.RefreshToken.ShouldMatch("^[A-Za-z0-9_-]{43}$");
        session.RefreshExpiresInSeconds.ShouldBe(8 * 3600);
        (await Me(identity, session.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Refreshing_issues_a_working_access_token_and_a_new_refresh_token_and_retires_the_old_one()
    {
        using var factory = Harness.IdentityFactory();
        using var identity = factory.CreateClient();
        var (email, first) = await SignedUpAsync(identity);

        var second = await Harness.RefreshAsync(identity, first.RefreshToken);

        second.RefreshToken.ShouldNotBe(first.RefreshToken);
        second.AccessToken.ShouldNotBe(first.AccessToken);
        second.CustomerId.ShouldBe(first.CustomerId);
        second.TenantId.ShouldBe(first.TenantId);
        var me = await Me(identity, second.AccessToken);
        me.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await me.Content.ReadFromJsonAsync<ProfileResponse>())!.Email.ShouldBe(email);
        (await Harness.RefreshRawAsync(identity, first.RefreshToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Reusing_a_spent_token_over_http_revokes_the_family_counts_the_metric_and_the_newest_token_dies_too()
    {
        using var metrics = new MetricRecorder();
        using var factory = Harness.IdentityFactory();
        using var identity = factory.CreateClient();
        var (_, first) = await SignedUpAsync(identity);
        var second = await Harness.RefreshAsync(identity, first.RefreshToken);

        (await Harness.RefreshRawAsync(identity, first.RefreshToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        (await Harness.RefreshRawAsync(identity, second.RefreshToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        metrics.Sum("lab.identity.refresh", "outcome", "reused").ShouldBe(1);
        metrics.Sum("lab.identity.refresh", "outcome", "rotated").ShouldBe(1);
        metrics.Sum("lab.identity.refresh", "outcome", "rejected").ShouldBe(1);
    }

    [Fact]
    public async Task Unknown_reused_expired_and_malformed_tokens_get_the_same_401_problem()
    {
        var clock = new TestClock();
        using var factory = Harness.IdentityFactory(clock: clock);
        using var identity = factory.CreateClient();
        var (_, spent) = await SignedUpAsync(identity);
        await Harness.RefreshAsync(identity, spent.RefreshToken);
        var (_, aging) = await SignedUpAsync(identity);

        var reused = await ProblemOf(await Harness.RefreshRawAsync(identity, spent.RefreshToken));
        var unknown = await ProblemOf(await Harness.RefreshRawAsync(identity, "A1b2C3d4E5f6G7h8I9j0K1l2M3n4O5p6Q7r8S9t0U1v"));
        var empty = await ProblemOf(await Harness.RefreshRawAsync(identity, string.Empty));
        var oversized = await ProblemOf(await Harness.RefreshRawAsync(identity, new string('x', 50_000)));
        var withoutBody = await ProblemOf(await Harness.RefreshRawAsync(identity, null));
        clock.Advance(TimeSpan.FromHours(8) + TimeSpan.FromSeconds(5));
        var expired = await ProblemOf(await Harness.RefreshRawAsync(identity, aging.RefreshToken));

        unknown.Status.ShouldBe(HttpStatusCode.Unauthorized);
        unknown.Title.ShouldBe("identity.invalid_refresh_token");
        unknown.MediaType.ShouldBe("application/problem+json");
        foreach (var other in new[] { reused, empty, oversized, withoutBody, expired })
        {
            other.ShouldBe(unknown);
        }
    }

    [Fact]
    public async Task Concurrent_refreshes_with_the_same_token_over_http_let_exactly_one_win()
    {
        using var factory = Harness.IdentityFactory();
        using var identity = factory.CreateClient();
        for (var round = 0; round < 5; round++)
        {
            var (_, session) = await SignedUpAsync(identity);
            using var gate = new ManualResetEventSlim(false);
            var attempts = Enumerable.Range(0, 12).Select(_ => Task.Run(async () =>
            {
                gate.Wait();
                return await Harness.RefreshRawAsync(identity, session.RefreshToken);
            })).ToArray();

            gate.Set();
            var responses = await Task.WhenAll(attempts);

            responses.Count(r => r.StatusCode == HttpStatusCode.OK).ShouldBe(1);
            responses.Count(r => r.StatusCode == HttpStatusCode.Unauthorized).ShouldBe(11);
        }
    }

    [Fact]
    public async Task A_locked_customer_cannot_refresh()
    {
        using var factory = Harness.IdentityFactory();
        using var identity = factory.CreateClient();
        var (email, session) = await SignedUpAsync(identity);
        for (var i = 0; i < 5; i++)
        {
            (await Harness.LoginRawAsync(identity, email, "wrong password here")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        (await Harness.LoginRawAsync(identity, email)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        var refreshed = await Harness.RefreshRawAsync(identity, session.RefreshToken);

        refreshed.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Logout_with_the_refresh_token_in_the_body_revokes_the_access_token_and_the_family()
    {
        using var factory = Harness.IdentityFactory();
        using var identity = factory.CreateClient();
        var (_, first) = await SignedUpAsync(identity);
        var current = await Harness.RefreshAsync(identity, first.RefreshToken);

        (await LogoutAsync(identity, current.AccessToken, current.RefreshToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await Me(identity, current.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Harness.RefreshRawAsync(identity, current.RefreshToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Logout_with_only_a_bearer_still_works_and_leaves_the_refresh_token_to_expire_on_its_own()
    {
        using var factory = Harness.IdentityFactory();
        using var identity = factory.CreateClient();
        var (_, session) = await SignedUpAsync(identity);

        (await LogoutAsync(identity, session.AccessToken, null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await Me(identity, session.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Harness.RefreshRawAsync(identity, session.RefreshToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Logout_cannot_revoke_somebody_elses_refresh_family_and_still_answers_204()
    {
        using var factory = Harness.IdentityFactory();
        using var identity = factory.CreateClient();
        var (_, ana) = await SignedUpAsync(identity);
        var (_, bob) = await SignedUpAsync(identity);

        (await LogoutAsync(identity, bob.AccessToken, ana.RefreshToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await LogoutAsync(identity, ana.AccessToken, "not-a-token")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await Harness.RefreshRawAsync(identity, ana.RefreshToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Refresh_has_its_own_rate_limit_with_a_retry_after_and_does_not_spend_the_login_budget()
    {
        using var factory = Harness.IdentityFactory(new() { ["RateLimit:Refresh:Permit"] = "2", ["RateLimit:Refresh:WindowSeconds"] = "60", ["RateLimit:Login:Permit"] = "3" });
        using var identity = factory.CreateClient();
        var email = NewEmail();
        await Harness.RegisterConfirmedAsync(identity, email, ip: "203.0.113.80");
        var login = await Harness.LoginRawAsync(identity, email, ip: "203.0.113.80");
        var session = (await login.Content.ReadFromJsonAsync<SessionResponse>())!;

        (await Harness.RefreshRawAsync(identity, "unknown-one", "203.0.113.80")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Harness.RefreshRawAsync(identity, "unknown-two", "203.0.113.80")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var limited = await Harness.RefreshRawAsync(identity, session.RefreshToken, "203.0.113.80");

        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBeInRange(1, 60);
        (await limited.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString().ShouldBe("rate_limited");
        (await Harness.LoginRawAsync(identity, email, ip: "203.0.113.80")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Harness.RefreshRawAsync(identity, session.RefreshToken, "203.0.113.81")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_refresh_lifetime_follows_configuration_and_a_value_out_of_bounds_stops_the_service()
    {
        using (var factory = Harness.IdentityFactory(new() { ["Auth:RefreshHours"] = "2" }))
        {
            using var identity = factory.CreateClient();
            (await SignedUpAsync(identity)).Session.RefreshExpiresInSeconds.ShouldBe(2 * 3600);
        }

        foreach (var bad in new[] { "0", "721" })
        {
            using var broken = Harness.IdentityFactory(new() { ["Auth:RefreshHours"] = bad });
            Should.Throw<InvalidOperationException>(() => broken.CreateClient()).Message.ShouldContain("Auth:RefreshHours");
        }
    }

    [Fact]
    public async Task The_contract_documents_200_401_and_429_on_refresh_and_the_new_session_fields()
    {
        using var factory = Harness.IdentityFactory();
        using var identity = factory.CreateClient();

        var document = JsonNode.Parse(await identity.GetStringAsync("/openapi/v1.json"))!;

        var responses = document["paths"]!["/sessions/refresh"]!["post"]!["responses"]!.AsObject();
        responses.ContainsKey("200").ShouldBeTrue();
        responses.ContainsKey("401").ShouldBeTrue();
        responses["429"]!["headers"]!.AsObject().ContainsKey("Retry-After").ShouldBeTrue();
        var required = document["components"]!["schemas"]!["SessionResponse"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        required.ShouldContain("refreshToken");
        required.ShouldContain("refreshExpiresInSeconds");
    }

    [Fact]
    public async Task When_the_refresh_store_is_down_the_answer_is_a_server_error_never_an_acceptance()
    {
        using var factory = Harness.IdentityFactory().WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.RemoveAll<IRefreshTokenStore>();
            services.AddSingleton<IRefreshTokenStore>(new DownStore());
        }));
        using var identity = factory.CreateClient();

        var response = await Harness.RefreshRawAsync(identity, RefreshTokens.NewValue());

        ((int)response.StatusCode).ShouldBeGreaterThanOrEqualTo(500);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        (await response.Content.ReadAsStringAsync()).ShouldNotContain("down on purpose");
    }

    private sealed class DownStore : IRefreshTokenStore
    {
        public Task InsertAsync(RefreshToken token, CancellationToken ct) => throw new InvalidOperationException("down on purpose");

        public Task<RefreshConsumption> ConsumeAsync(string hash, string replacedBy, DateTimeOffset now, CancellationToken ct) => throw new InvalidOperationException("down on purpose");

        public Task<RefreshToken?> FindAsync(string hash, CancellationToken ct) => throw new InvalidOperationException("down on purpose");

        public Task RevokeFamilyAsync(Guid familyId, CancellationToken ct) => throw new InvalidOperationException("down on purpose");

        public Task RevokeForCustomerAsync(Guid customerId, CancellationToken ct) => throw new InvalidOperationException("down on purpose");
    }

    [Fact]
    public async Task The_refresh_token_is_never_in_the_access_token()
    {
        using var factory = Harness.IdentityFactory();
        using var identity = factory.CreateClient();

        var (_, session) = await SignedUpAsync(identity);

        session.AccessToken.ShouldNotContain(session.RefreshToken);
        session.AccessToken.Split('.').Length.ShouldBe(3);
        session.RefreshToken.ShouldNotContain(".");
    }
}

/// <summary>The refresh counter carries only the outcome tag and the meter is shared by the whole test process, so tests that count it run alone, after every parallel test.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RefreshCounterRunsAlone
{
    public const string Name = "refresh counter";
}

public sealed class MongoRefreshTokenStoreTests
{
    private static (IMongoClient Client, string Database, Host.MongoRefreshTokenStore Store) Open()
    {
        var client = new MongoClient(RequiresInfraFactAttribute.MongoConnection);
        var database = $"refresh_test_{Guid.NewGuid():N}";
        return (client, database, new Host.MongoRefreshTokenStore(client, database));
    }

    private static RefreshToken Token(string value, Guid? family = null, TimeSpan? lives = null) =>
        new(RefreshTokens.HashOf(value), family ?? Guid.NewGuid(), Guid.NewGuid(), "default", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + (lives ?? TimeSpan.FromHours(1)));

    [RequiresInfraFact(27017)]
    public async Task Consuming_marks_the_token_used_once_and_a_second_presentation_is_reuse()
    {
        var (client, database, store) = Open();
        try
        {
            var token = Token("first");
            await store.InsertAsync(token, CancellationToken.None);

            var rotated = await store.ConsumeAsync(token.Hash, "next-hash", DateTimeOffset.UtcNow, CancellationToken.None);
            var again = await store.ConsumeAsync(token.Hash, "other-hash", DateTimeOffset.UtcNow, CancellationToken.None);
            var unknown = await store.ConsumeAsync(RefreshTokens.HashOf("nobody"), "x", DateTimeOffset.UtcNow, CancellationToken.None);

            rotated.Outcome.ShouldBe(RefreshOutcome.Rotated);
            rotated.Token!.UsedAt.ShouldBeNull();
            again.Outcome.ShouldBe(RefreshOutcome.Reused);
            again.Token!.UsedAt.ShouldNotBeNull();
            again.Token.ReplacedBy.ShouldBe("next-hash");
            unknown.Outcome.ShouldBe(RefreshOutcome.Rejected);
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [RequiresInfraFact(27017)]
    public async Task Racing_consumers_over_mongo_let_exactly_one_win()
    {
        var (client, database, store) = Open();
        try
        {
            for (var round = 0; round < 10; round++)
            {
                var token = Token($"race-{round}");
                await store.InsertAsync(token, CancellationToken.None);
                using var gate = new ManualResetEventSlim(false);
                var attempts = Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
                {
                    gate.Wait();
                    return await store.ConsumeAsync(token.Hash, $"next-{i}", DateTimeOffset.UtcNow, CancellationToken.None);
                })).ToArray();

                gate.Set();
                var results = await Task.WhenAll(attempts);

                results.Count(r => r.Outcome == RefreshOutcome.Rotated).ShouldBe(1);
                results.Count(r => r.Outcome == RefreshOutcome.Reused).ShouldBe(15);
            }
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [RequiresInfraFact(27017)]
    public async Task An_expired_token_is_rejected_the_family_is_revoked_together_and_nothing_stores_the_raw_value()
    {
        var (client, database, store) = Open();
        try
        {
            var family = Guid.NewGuid();
            var one = Token("raw-secret-one", family);
            var two = Token("raw-secret-two", family);
            var other = Token("raw-secret-other");
            var expired = Token("raw-secret-expired", lives: TimeSpan.FromMilliseconds(1));
            foreach (var t in new[] { one, two, other, expired })
            {
                await store.InsertAsync(t, CancellationToken.None);
            }

            await Task.Delay(50);
            (await store.ConsumeAsync(expired.Hash, "x", DateTimeOffset.UtcNow, CancellationToken.None)).Outcome.ShouldBe(RefreshOutcome.Rejected);
            await store.RevokeFamilyAsync(family, CancellationToken.None);

            (await store.FindAsync(one.Hash, CancellationToken.None)).ShouldBeNull();
            (await store.FindAsync(two.Hash, CancellationToken.None)).ShouldBeNull();
            (await store.FindAsync(other.Hash, CancellationToken.None)).ShouldNotBeNull();
            var documents = await client.GetDatabase(database).GetCollection<BsonDocument>("refresh_tokens").Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
            documents.Count.ShouldBe(2);
            documents.Any(d => d.ToString().Contains("raw-secret")).ShouldBeFalse();
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [RequiresInfraFact(27017)]
    public async Task The_collection_has_a_unique_index_on_the_hash_and_a_ttl_index_on_the_expiry()
    {
        var (client, database, store) = Open();
        try
        {
            var token = Token("dup");
            await store.InsertAsync(token, CancellationToken.None);

            await Should.ThrowAsync<MongoWriteException>(() => store.InsertAsync(token, CancellationToken.None));

            var indexes = await (await client.GetDatabase(database).GetCollection<BsonDocument>("refresh_tokens").Indexes.ListAsync()).ToListAsync();
            indexes.Single(i => i["name"] == "hash_1")["unique"].AsBoolean.ShouldBeTrue();
            indexes.Single(i => i["name"] == "expiresAt_1")["expireAfterSeconds"].ToInt32().ShouldBe(0);
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [RequiresInfraFact(27017)]
    public async Task The_whole_flow_works_over_http_with_the_mongo_store_and_survives_a_restart_of_the_service()
    {
        var database = $"identity_refresh_{Guid.NewGuid():N}";
        var config = new Dictionary<string, string?> { ["Mongo:ConnectionString"] = RequiresInfraFactAttribute.MongoConnection, ["Mongo:Database"] = database };
        var client = new MongoClient(RequiresInfraFactAttribute.MongoConnection);
        try
        {
            string refresh;
            string email = NewEmail();
            using (var first = Harness.IdentityFactory(config))
            {
                using var identity = first.CreateClient();
                await Harness.RegisterConfirmedAsync(identity, email);
                var session = await Harness.LoginAsync(identity, email);
                refresh = (await Harness.RefreshAsync(identity, session.RefreshToken)).RefreshToken;
                (await Harness.RefreshRawAsync(identity, session.RefreshToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            }

            using var second = Harness.IdentityFactory(config);
            using var again = second.CreateClient();
            (await Harness.RefreshRawAsync(again, refresh)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            var fresh = await Harness.LoginAsync(again, email);
            var rotated = await Harness.RefreshAsync(again, fresh.RefreshToken);
            (await Harness.RefreshRawAsync(again, rotated.RefreshToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";
}
