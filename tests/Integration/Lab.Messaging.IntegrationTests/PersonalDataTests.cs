using System.Security.Cryptography;
using Lab.Postgres;
using Lab.Privacy;
using Lab.TestSupport;
using Npgsql;

namespace Lab.Messaging.IntegrationTests;

public class PersonalDataTests
{
    private static readonly byte[] MasterKey = RandomNumberGenerator.GetBytes(32);

    private static PersonalDataOptions Options(string database, byte[]? master = null) =>
        new(PgSchema.Admin, database, Convert.ToBase64String(master ?? MasterKey));

    private static async Task DropAsync(string database)
    {
        NpgsqlConnection.ClearAllPools();
        await using var admin = NpgsqlDataSource.Create(PgSchema.Admin);
        await using var drop = admin.CreateCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)");
        await drop.ExecuteNonQueryAsync();
    }

    [RequiresInfraFact(5432)]
    public async Task Keys_survive_a_restart_and_are_gone_after_erase()
    {
        var database = "privacy_t" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var subject = Guid.NewGuid();
            await using var first = new PostgresKeyStore(Options(database));
            var created = await first.GetOrCreateAsync(subject, default);

            await using var second = new PostgresKeyStore(Options(database));
            (await second.FindAsync(subject, default)).ShouldBe(created);

            (await second.DeleteAsync(subject, default)).ShouldBeTrue();
            (await first.FindAsync(subject, default)).ShouldBeNull();
            (await second.DeleteAsync(subject, default)).ShouldBeFalse();
        }
        finally
        {
            await DropAsync(database);
        }
    }

    [RequiresInfraFact(5432)]
    public async Task Concurrent_creation_from_several_instances_settles_on_one_key()
    {
        var database = "privacy_t" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var subject = Guid.NewGuid();
            var stores = Enumerable.Range(0, 4).Select(_ => new PostgresKeyStore(Options(database))).ToList();

            var keys = await Task.WhenAll(stores.SelectMany(s => Enumerable.Range(0, 5).Select(_ => s.GetOrCreateAsync(subject, default))));

            keys.Select(Convert.ToBase64String).Distinct().Count().ShouldBe(1);
            foreach (var store in stores)
            {
                await store.DisposeAsync();
            }
        }
        finally
        {
            await DropAsync(database);
        }
    }

    [RequiresInfraFact(5432)]
    public async Task The_stored_key_is_wrapped_and_a_different_master_key_cannot_open_it()
    {
        var database = "privacy_t" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var subject = Guid.NewGuid();
            await using var store = new PostgresKeyStore(Options(database));
            var key = await store.GetOrCreateAsync(subject, default);

            await using var source = NpgsqlDataSource.Create(PostgresDatabase.WithDatabase(PgSchema.Admin, database));
            await using var read = source.CreateCommand("SELECT wrapped_key FROM subject_keys WHERE subject_id = @id");
            read.Parameters.AddWithValue("id", subject);
            var wrapped = (byte[])(await read.ExecuteScalarAsync())!;

            wrapped.ShouldNotBe(key);
            wrapped.Length.ShouldBeGreaterThan(key.Length);
            await using var other = new PostgresKeyStore(Options(database, RandomNumberGenerator.GetBytes(32)));
            await Should.ThrowAsync<CryptographicException>(() => other.FindAsync(subject, default));
        }
        finally
        {
            await DropAsync(database);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-base64!!")]
    [InlineData("c2hvcnQ=")]
    public void A_missing_or_short_master_key_refuses_to_start(string key)
    {
        Should.Throw<InvalidOperationException>(() => new PersonalDataOptions(PgSchema.Admin, "privacy", key).MasterKey())
            .Message.ShouldContain("openssl rand -base64 32");
    }
}
