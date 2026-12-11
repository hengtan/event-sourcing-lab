using System.Net;
using Lab.TestSupport;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lab.Identity.IntegrationTests;

public sealed class MongoConfirmationTokenStoreTests
{
    private static (IMongoClient Client, string Database, Host.MongoConfirmationTokenStore Store) Open()
    {
        var client = new MongoClient(RequiresInfraFactAttribute.MongoConnection);
        var database = $"confirm_test_{Guid.NewGuid():N}";
        return (client, database, new Host.MongoConfirmationTokenStore(client, database));
    }

    private static ConfirmationToken Token(string value, Guid? customer = null, TimeSpan? lives = null) =>
        new(ConfirmationTokens.HashOf(value), customer ?? Guid.NewGuid(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + (lives ?? TimeSpan.FromHours(1)));

    [RequiresInfraFact(27017)]
    public async Task A_token_is_consumed_once_and_a_second_presentation_finds_nothing()
    {
        var (client, database, store) = Open();
        try
        {
            var token = Token("first");
            await store.InsertAsync(token, CancellationToken.None);

            var first = await store.ConsumeAsync(token.Hash, DateTimeOffset.UtcNow, CancellationToken.None);
            var again = await store.ConsumeAsync(token.Hash, DateTimeOffset.UtcNow, CancellationToken.None);
            var unknown = await store.ConsumeAsync(ConfirmationTokens.HashOf("nobody"), DateTimeOffset.UtcNow, CancellationToken.None);

            first!.CustomerId.ShouldBe(token.CustomerId);
            again.ShouldBeNull();
            unknown.ShouldBeNull();
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [RequiresInfraFact(27017)]
    public async Task An_expired_token_is_not_consumed()
    {
        var (client, database, store) = Open();
        try
        {
            var token = Token("late", lives: TimeSpan.FromMinutes(1));
            await store.InsertAsync(token, CancellationToken.None);

            (await store.ConsumeAsync(token.Hash, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1), CancellationToken.None)).ShouldBeNull();
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [RequiresInfraFact(27017)]
    public async Task Sixteen_racing_consumers_over_mongo_let_exactly_one_win()
    {
        var (client, database, store) = Open();
        try
        {
            for (var round = 0; round < 10; round++)
            {
                var token = Token($"race-{round}");
                await store.InsertAsync(token, CancellationToken.None);

                var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => store.ConsumeAsync(token.Hash, DateTimeOffset.UtcNow, CancellationToken.None))));

                results.Count(r => r is not null).ShouldBe(1);
            }
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [RequiresInfraFact(27017)]
    public async Task Revoking_a_customer_removes_only_their_tokens()
    {
        var (client, database, store) = Open();
        try
        {
            var ana = Guid.NewGuid();
            var one = Token("one", ana);
            var two = Token("two", ana);
            var other = Token("other");
            foreach (var token in new[] { one, two, other })
            {
                await store.InsertAsync(token, CancellationToken.None);
            }

            await store.RevokeForCustomerAsync(ana, CancellationToken.None);

            (await store.ConsumeAsync(one.Hash, DateTimeOffset.UtcNow, CancellationToken.None)).ShouldBeNull();
            (await store.ConsumeAsync(two.Hash, DateTimeOffset.UtcNow, CancellationToken.None)).ShouldBeNull();
            (await store.ConsumeAsync(other.Hash, DateTimeOffset.UtcNow, CancellationToken.None)).ShouldNotBeNull();
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [RequiresInfraFact(27017)]
    public async Task Only_the_hash_is_stored_and_the_unique_and_ttl_indexes_exist()
    {
        var (client, database, store) = Open();
        try
        {
            await store.InsertAsync(Token("never-stored-in-clear"), CancellationToken.None);

            var collection = client.GetDatabase(database).GetCollection<BsonDocument>(Host.MongoConfirmationTokenStore.CollectionName);
            var documents = await collection.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
            documents.ShouldHaveSingleItem().ToJson().ShouldNotContain("never-stored-in-clear");
            var indexes = await (await collection.Indexes.ListAsync()).ToListAsync();
            indexes.ShouldContain(i => i["name"].AsString == "hash_1" && i.GetValue("unique", false).AsBoolean);
            indexes.ShouldContain(i => i["name"].AsString == "expiresAt_1" && i.Contains("expireAfterSeconds"));
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [RequiresInfraFact(27017)]
    public async Task The_whole_flow_works_over_http_with_mongo_and_an_account_saved_before_confirmation_existed_still_signs_in()
    {
        var database = $"identity_confirm_{Guid.NewGuid():N}";
        var client = new MongoClient(RequiresInfraFactAttribute.MongoConnection);
        var config = new Dictionary<string, string?> { ["Mongo:ConnectionString"] = RequiresInfraFactAttribute.MongoConnection, ["Mongo:Database"] = database };
        try
        {
            var email = $"user-{Guid.NewGuid():N}@example.com";
            var legacy = $"legacy-{Guid.NewGuid():N}@example.com";
            using (var factory = Harness.IdentityFactory(config))
            {
                using var identity = factory.CreateClient();
                (await Harness.RegisterAsync(identity, email)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
                (await Harness.LoginRawAsync(identity, email)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
                var token = await Harness.ConfirmationTokenAsync(identity, email);
                (await Harness.ConfirmRawAsync(identity, token)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
                (await Harness.ConfirmRawAsync(identity, token)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

                await Harness.RegisterConfirmedAsync(identity, legacy);
                var customers = client.GetDatabase(database).GetCollection<BsonDocument>("customers");
                var saved = await customers.Find(new BsonDocument("Email", legacy)).FirstAsync();
                saved.Contains("Pending").ShouldBeTrue();
                await customers.UpdateOneAsync(new BsonDocument("Email", legacy), Builders<BsonDocument>.Update.Unset("Pending"));
            }

            using var restarted = Harness.IdentityFactory(config);
            using var again = restarted.CreateClient();
            (await Harness.LoginRawAsync(again, email)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await Harness.LoginRawAsync(again, legacy)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }
}
