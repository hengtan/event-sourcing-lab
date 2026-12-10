using System.Security.Claims;
using Lab.Auth;
using Lab.Auth.Mongo;
using Lab.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace Lab.BuildingBlocks.Tests;

public sealed class TokenRevocationTests
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));

    private static ClaimsPrincipal Principal(string? jti, long? exp)
    {
        var claims = new List<Claim>();
        if (jti is not null)
        {
            claims.Add(new Claim(TokenRevocationExtensions.TokenId, jti));
        }

        if (exp is not null)
        {
            claims.Add(new Claim(TokenRevocationExtensions.Expiry, exp.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    [Fact]
    public async Task A_revoked_id_is_reported_revoked_until_its_expiry_and_other_ids_are_not()
    {
        var store = new InMemoryTokenRevocationStore(_clock);

        await store.RevokeAsync("a", _clock.GetUtcNow().AddMinutes(10), default);

        (await store.IsRevokedAsync("a", default)).ShouldBeTrue();
        (await store.IsRevokedAsync("b", default)).ShouldBeFalse();
        _clock.Advance(TimeSpan.FromMinutes(11));
        (await store.IsRevokedAsync("a", default)).ShouldBeFalse();
    }

    [Fact]
    public async Task Expired_entries_are_purged_on_the_next_write_and_on_demand()
    {
        var store = new InMemoryTokenRevocationStore(_clock);
        await store.RevokeAsync("old1", _clock.GetUtcNow().AddMinutes(1), default);
        await store.RevokeAsync("old2", _clock.GetUtcNow().AddMinutes(2), default);
        await store.RevokeAsync("live", _clock.GetUtcNow().AddHours(1), default);
        store.Count.ShouldBe(3);

        _clock.Advance(TimeSpan.FromMinutes(5));
        await store.RevokeAsync("new", _clock.GetUtcNow().AddMinutes(10), default);

        store.Count.ShouldBe(2);
        (await store.IsRevokedAsync("live", default)).ShouldBeTrue();
        (await store.IsRevokedAsync("new", default)).ShouldBeTrue();

        _clock.Advance(TimeSpan.FromHours(2));
        store.Purge().ShouldBe(2);
        store.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Revoking_twice_is_harmless()
    {
        var store = new InMemoryTokenRevocationStore(_clock);

        await store.RevokeAsync("a", _clock.GetUtcNow().AddMinutes(10), default);
        await store.RevokeAsync("a", _clock.GetUtcNow().AddMinutes(10), default);

        store.Count.ShouldBe(1);
    }

    [Fact]
    public async Task The_current_token_is_revoked_for_its_expiry_plus_the_clock_skew()
    {
        var store = new InMemoryTokenRevocationStore(_clock);
        var exp = _clock.GetUtcNow().AddMinutes(10).ToUnixTimeSeconds();

        (await store.RevokeCurrentAsync(Principal("t1", exp), default)).ShouldBeTrue();

        _clock.Advance(TimeSpan.FromMinutes(10) + AuthExtensions.ClockSkew - TimeSpan.FromSeconds(1));
        (await store.IsRevokedAsync("t1", default)).ShouldBeTrue();
        _clock.Advance(TimeSpan.FromSeconds(2));
        (await store.IsRevokedAsync("t1", default)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(null, 1L)]
    [InlineData("", 1L)]
    [InlineData("t1", null)]
    public async Task A_token_without_an_id_or_an_expiry_cannot_be_revoked(string? jti, long? exp)
    {
        var store = new InMemoryTokenRevocationStore(_clock);

        (await store.RevokeCurrentAsync(Principal(jti, exp), default)).ShouldBeFalse();

        store.Count.ShouldBe(0);
    }

    [Fact]
    public void Mongo_is_wired_only_when_a_connection_is_configured()
    {
        var none = new ServiceCollection();
        none.AddMongoTokenRevocation(new ConfigurationBuilder().Build());
        none.ShouldBeEmpty();

        var shared = new ServiceCollection();
        shared.AddMongoTokenRevocation(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Mongo:ConnectionString"] = "mongodb://localhost:1" }).Build());
        shared.ShouldContain(d => d.ServiceType == typeof(ITokenRevocationStore));
    }

    [RequiresInfraFact(27017)]
    public async Task Two_services_sharing_one_mongo_see_each_others_revocations_and_the_expiry_index_exists()
    {
        var database = $"auth_test_{Guid.NewGuid():N}";
        var client = new MongoClient(RequiresInfraFactAttribute.MongoConnection);
        try
        {
            var identity = new MongoTokenRevocationStore(client, database, _clock);
            var accounts = new MongoTokenRevocationStore(client, database, _clock);

            await identity.RevokeAsync("shared", _clock.GetUtcNow().AddMinutes(10), default);
            await identity.RevokeAsync("shared", _clock.GetUtcNow().AddMinutes(10), default);

            (await accounts.IsRevokedAsync("shared", default)).ShouldBeTrue();
            (await accounts.IsRevokedAsync("other", default)).ShouldBeFalse();
            _clock.Advance(TimeSpan.FromMinutes(11));
            (await accounts.IsRevokedAsync("shared", default)).ShouldBeFalse();

            var indexes = await (await client.GetDatabase(database).GetCollection<MongoDB.Bson.BsonDocument>(MongoTokenRevocationStore.CollectionName).Indexes.ListAsync()).ToListAsync();
            indexes.ShouldContain(i => i.Contains("expireAfterSeconds") && i["key"].AsBsonDocument.Contains(MongoTokenRevocationStore.ExpiresField));
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }
}
