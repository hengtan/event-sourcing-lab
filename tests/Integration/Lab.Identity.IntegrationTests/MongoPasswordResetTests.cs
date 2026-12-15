using System.Net;
using Lab.TestSupport;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lab.Identity.IntegrationTests;

public sealed class MongoPasswordResetTests
{
    private const string NewPassword = "a brand new long password";

    private static Customer Pending(string email, DateTimeOffset? since) =>
        new(Guid.CreateVersion7(), email, "hash", null, false, 0, 0, null, Pending: true, PendingSince: since);

    [RequiresInfraFact(27017)]
    public async Task The_reset_works_over_http_with_mongo_and_leaves_only_hashes_and_ttl_indexes_behind()
    {
        var database = $"identity_reset_{Guid.NewGuid():N}";
        var client = new MongoClient(RequiresInfraFactAttribute.MongoConnection);
        var config = new Dictionary<string, string?>
        {
            ["Mongo:ConnectionString"] = RequiresInfraFactAttribute.MongoConnection,
            ["Mongo:Database"] = database,
            ["Auth:Revocation:Database"] = database,
        };
        try
        {
            using var factory = Harness.IdentityFactory(config);
            using var identity = factory.CreateClient();
            var email = $"user-{Guid.NewGuid():N}@example.com";
            await Harness.RegisterConfirmedAsync(identity, email);
            var before = await Harness.LoginAsync(identity, email);
            (await Harness.RequestResetRawAsync(identity, email)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            var token = await Harness.ResetTokenAsync(identity, email);

            (await Harness.ResetRawAsync(identity, token, NewPassword)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

            (await identity.SendAsync(Harness.Authed(HttpMethod.Get, "/me", before.AccessToken))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            (await Harness.RefreshRawAsync(identity, before.RefreshToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            (await Harness.ResetRawAsync(identity, token, NewPassword)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await Harness.LoginRawAsync(identity, email)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            (await Harness.LoginRawAsync(identity, email, NewPassword)).StatusCode.ShouldBe(HttpStatusCode.OK);

            var db = client.GetDatabase(database);
            var resets = await db.GetCollection<BsonDocument>(Host.MongoPasswordResetTokenStore.ResetCollectionName).Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
            resets.ShouldBeEmpty();
            foreach (var name in new[] { Host.MongoPasswordResetTokenStore.ResetCollectionName, Host.MongoIssuedAccessTokenStore.CollectionName })
            {
                var indexes = await (await db.GetCollection<BsonDocument>(name).Indexes.ListAsync()).ToListAsync();
                indexes.ShouldContain(i => i.Contains("expireAfterSeconds") && i["key"].AsBsonDocument.Contains("expiresAt"));
            }

            var issued = await db.GetCollection<BsonDocument>(Host.MongoIssuedAccessTokenStore.CollectionName).Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
            issued.Count.ShouldBeGreaterThanOrEqualTo(2);
            issued.Select(d => d.ToJson()).ShouldAllBe(json => !json.Contains(before.AccessToken));
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [RequiresInfraFact(27017)]
    public async Task A_stale_save_is_dropped_and_a_legacy_document_without_the_field_still_saves()
    {
        var database = $"identity_stale_{Guid.NewGuid():N}";
        var client = new MongoClient(RequiresInfraFactAttribute.MongoConnection);
        try
        {
            var store = new Host.MongoCustomerStore(client, database);
            var customer = new Customer(Guid.CreateVersion7(), $"user-{Guid.NewGuid():N}@example.com", "old-hash", null, false, 0, 0, null);
            await store.TryInsertAsync(customer, CancellationToken.None);
            var raw = client.GetDatabase(database).GetCollection<BsonDocument>("customers");
            await raw.UpdateOneAsync(new BsonDocument("_id", new BsonBinaryData(customer.Id, GuidRepresentation.Standard)), Builders<BsonDocument>.Update.Unset("PasswordChangedAt"));

            await store.SaveAsync(customer with { FailedAttempts = 2 }, CancellationToken.None);
            (await store.GetAsync(customer.Id, CancellationToken.None))!.FailedAttempts.ShouldBe(2);

            var changedAt = DateTimeOffset.UtcNow;
            (await store.ChangePasswordAsync(customer with { PasswordHash = "new-hash", PasswordChangedAt = changedAt }, null, CancellationToken.None)).ShouldBeTrue();
            (await store.ChangePasswordAsync(customer with { PasswordHash = "other-hash", PasswordChangedAt = DateTimeOffset.UtcNow }, null, CancellationToken.None)).ShouldBeFalse();
            await store.SaveAsync(customer with { FailedAttempts = 4 }, CancellationToken.None);

            var stored = (await store.GetAsync(customer.Id, CancellationToken.None))!;
            stored.PasswordHash.ShouldBe("new-hash");
            stored.PasswordChangedAt.ShouldBe(changedAt);
            await store.SaveAsync(stored with { FailedAttempts = 1 }, CancellationToken.None);
            (await store.GetAsync(customer.Id, CancellationToken.None))!.FailedAttempts.ShouldBe(1);
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [RequiresInfraFact(27017)]
    public async Task A_reset_keeps_fields_written_meanwhile_and_a_stale_pending_copy_cannot_undo_a_confirmation()
    {
        var database = $"identity_fields_{Guid.NewGuid():N}";
        var client = new MongoClient(RequiresInfraFactAttribute.MongoConnection);
        try
        {
            var store = new Host.MongoCustomerStore(client, database);
            var active = new Customer(Guid.CreateVersion7(), $"user-{Guid.NewGuid():N}@example.com", "old-hash", null, false, 0, 3, DateTimeOffset.UtcNow.AddMinutes(5));
            await store.TryInsertAsync(active, CancellationToken.None);
            await store.SaveAsync(active with { TotpSecret = "enabled meanwhile", TotpEnabled = true }, CancellationToken.None);

            var changedAt = DateTimeOffset.UtcNow;
            (await store.ChangePasswordAsync(active with { PasswordHash = "new-hash", FailedAttempts = 0, LockedUntil = null, PasswordChangedAt = changedAt }, null, CancellationToken.None)).ShouldBeTrue();

            var stored = (await store.GetAsync(active.Id, CancellationToken.None))!;
            stored.PasswordHash.ShouldBe("new-hash");
            stored.FailedAttempts.ShouldBe(0);
            stored.LockedUntil.ShouldBeNull();
            stored.PasswordChangedAt.ShouldBe(changedAt);
            stored.TotpEnabled.ShouldBeTrue();
            stored.TotpSecret.ShouldBe("enabled meanwhile");

            var pending = Pending($"user-{Guid.NewGuid():N}@example.com", DateTimeOffset.UtcNow);
            await store.TryInsertAsync(pending, CancellationToken.None);
            await store.SaveAsync(pending with { Pending = false }, CancellationToken.None);
            await store.SaveAsync(pending with { PendingSince = DateTimeOffset.UtcNow }, CancellationToken.None);
            (await store.GetAsync(pending.Id, CancellationToken.None))!.Pending.ShouldBeFalse();
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }

    [RequiresInfraFact(27017)]
    public async Task The_sweep_deletes_only_old_pending_accounts_backfills_legacy_ones_and_frees_the_email()
    {
        var database = $"identity_sweep_{Guid.NewGuid():N}";
        var client = new MongoClient(RequiresInfraFactAttribute.MongoConnection);
        try
        {
            var store = new Host.MongoCustomerStore(client, database);
            var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
            var cutoff = now.AddDays(-7);
            var old = Pending("old@example.com", cutoff.AddTicks(-1));
            var edge = Pending("edge@example.com", cutoff.AddMilliseconds(500));
            var legacy = Pending("legacy@example.com", null);
            var confirmed = new Customer(Guid.CreateVersion7(), "confirmed@example.com", "hash", null, false, 0, 0, null);
            foreach (var c in new[] { old, edge, legacy, confirmed })
            {
                await store.TryInsertAsync(c, CancellationToken.None);
            }

            await client.GetDatabase(database).GetCollection<BsonDocument>("customers").UpdateOneAsync(new BsonDocument("Email", "legacy@example.com"), Builders<BsonDocument>.Update.Unset("PendingSince"));

            (await store.DeletePendingOlderThanAsync(cutoff, now, CancellationToken.None)).ShouldBe(1);

            (await store.FindByEmailAsync("old@example.com", CancellationToken.None)).ShouldBeNull();
            (await store.FindByEmailAsync("edge@example.com", CancellationToken.None)).ShouldNotBeNull();
            (await store.FindByEmailAsync("confirmed@example.com", CancellationToken.None)).ShouldNotBeNull();
            (await store.FindByEmailAsync("legacy@example.com", CancellationToken.None))!.PendingSince.ShouldBe(now);
            (await store.TryInsertAsync(Pending("old@example.com", now), CancellationToken.None)).ShouldBeTrue();
            (await store.DeletePendingOlderThanAsync(now.AddDays(1), now, CancellationToken.None)).ShouldBe(3);
        }
        finally
        {
            await client.DropDatabaseAsync(database);
        }
    }
}
