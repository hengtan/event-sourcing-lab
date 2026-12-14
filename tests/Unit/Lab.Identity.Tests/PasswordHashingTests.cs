using System.Security.Cryptography;
using Konscious.Security.Cryptography;
using Lab.Auth;

namespace Lab.Identity.Tests;

internal static class TestHashers
{
    public static readonly Argon2Parameters Cheap = new(1024, 1, 1);

    public static readonly PepperKeyRing Ring = Peppers("p1", "p1");

    public static readonly PasswordHasher Fast = new(Cheap, Ring);

    public static PepperKeyRing Peppers(string current, params string[] ids) =>
        new(current, ids.ToDictionary(id => id, _ => RandomNumberGenerator.GetBytes(PepperKeyRing.MinimumKeyBytes)));

    public static string LegacyPbkdf2(string password, int iterations = 600_000)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }
}

public sealed class PasswordHasherTests
{
    private const string Password = "correct horse battery";

    private static Dictionary<string, byte[]> Keys(params string[] ids) =>
        ids.ToDictionary(id => id, _ => RandomNumberGenerator.GetBytes(PepperKeyRing.MinimumKeyBytes));

    [Fact]
    public void The_argon2id_implementation_matches_the_rfc_9106_test_vector()
    {
        using var argon = new Argon2id(Enumerable.Repeat((byte)1, 32).ToArray())
        {
            Salt = Enumerable.Repeat((byte)2, 16).ToArray(),
            KnownSecret = Enumerable.Repeat((byte)3, 8).ToArray(),
            AssociatedData = Enumerable.Repeat((byte)4, 12).ToArray(),
            MemorySize = 32,
            Iterations = 3,
            DegreeOfParallelism = 4,
        };

        Convert.ToHexString(argon.GetBytes(32)).ShouldBe("0D640DF58D78766C08C037A34A8B53C9D01EF0452D75B65EB52520E96B01E659");
    }

    [Fact]
    public void A_new_hash_is_argon2id_with_version_parameters_and_key_id_and_its_own_salt()
    {
        var hasher = new PasswordHasher(new Argon2Parameters(2048, 2, 2), TestHashers.Peppers("p1", "p1"));

        var first = hasher.Hash(Password);
        var second = hasher.Hash(Password);

        first.ShouldStartWith("argon2id$v=1$m=2048,t=2,p=2$k=p1$");
        first.Split('$').Length.ShouldBe(6);
        first.ShouldNotBe(second);
        first.ShouldNotContain("correct");
        hasher.Verify(Password, first).ShouldBe(PasswordCheck.Valid);
        hasher.Verify("correct horse batterz", first).ShouldBe(PasswordCheck.Failed);
    }

    [Fact]
    public void The_default_parameters_are_64_mib_three_passes_and_four_lanes() =>
        Argon2Parameters.Default.ShouldBe(new Argon2Parameters(65_536, 3, 4));

    [Fact]
    public void A_legacy_pbkdf2_hash_still_verifies_and_is_reported_as_outdated()
    {
        var legacy = TestHashers.LegacyPbkdf2(Password);

        TestHashers.Fast.Verify(Password, legacy).ShouldBe(PasswordCheck.ValidButOutdated);
        TestHashers.Fast.Verify("wrong password here", legacy).ShouldBe(PasswordCheck.Failed);
    }

    [Fact]
    public void Other_parameters_verify_but_ask_for_a_rehash()
    {
        var ring = TestHashers.Peppers("p1", "p1");
        var old = new PasswordHasher(new Argon2Parameters(1024, 1, 1), ring).Hash(Password);
        var current = new PasswordHasher(new Argon2Parameters(2048, 2, 1), ring);

        current.Verify(Password, old).ShouldBe(PasswordCheck.ValidButOutdated);
        current.Verify(Password, current.Hash(Password)).ShouldBe(PasswordCheck.Valid);
    }

    [Fact]
    public void A_wrong_pepper_under_the_same_key_id_never_verifies()
    {
        var stored = new PasswordHasher(TestHashers.Cheap, TestHashers.Peppers("p1", "p1")).Hash(Password);
        var otherSecret = new PasswordHasher(TestHashers.Cheap, TestHashers.Peppers("p1", "p1"));

        otherSecret.Verify(Password, stored).ShouldBe(PasswordCheck.Failed);
    }

    [Fact]
    public void Rotation_keeps_old_hashes_valid_until_their_key_is_removed()
    {
        var keys = Keys("p1", "p2");
        var beforeRotation = new PasswordHasher(TestHashers.Cheap, new PepperKeyRing("p1", new Dictionary<string, byte[]> { ["p1"] = keys["p1"] }));
        var duringRotation = new PasswordHasher(TestHashers.Cheap, new PepperKeyRing("p2", keys));
        var afterRotation = new PasswordHasher(TestHashers.Cheap, new PepperKeyRing("p2", new Dictionary<string, byte[]> { ["p2"] = keys["p2"] }));

        var old = beforeRotation.Hash(Password);
        duringRotation.Verify(Password, old).ShouldBe(PasswordCheck.ValidButOutdated);

        var rehashed = duringRotation.Hash(Password);
        rehashed.ShouldContain("$k=p2$");
        afterRotation.Verify(Password, rehashed).ShouldBe(PasswordCheck.Valid);
        afterRotation.Verify(Password, old).ShouldBe(PasswordCheck.Failed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain-text")]
    [InlineData("md5$1$a$b")]
    [InlineData("argon2id")]
    [InlineData("argon2id$")]
    [InlineData("argon2id$v=2$m=1024,t=1,p=1$k=p1$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("argon2id$v=0$m=1024,t=1,p=1$k=p1$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("argon2id$v=1$m=99999999,t=1,p=1$k=p1$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("argon2id$v=1$m=1024,t=0,p=1$k=p1$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("argon2id$v=1$m=1024,t=1,p=0$k=p1$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("argon2id$v=1$m=-1024,t=1,p=1$k=p1$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("argon2id$v=1$t=1,m=1024,p=1$k=p1$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("argon2id$v=1$m=1024,t=1,p=1$k=unknown$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("argon2id$v=1$m=1024,t=1,p=1$k=$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("argon2id$v=1$m=1024,t=1,p=1$p1$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("argon2id$v=1$m=1024,t=1,p=1$k=p1$not*base64*at*all*here$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("argon2id$v=1$m=1024,t=1,p=1$k=p1$AAAA$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("argon2id$v=1$m=1024,t=1,p=1$k=p1$AAAAAAAAAAAAAAAAAAAAAA==$AAAA")]
    [InlineData("argon2id$v=1$m=1024,t=1,p=1$k=p1$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=$extra")]
    [InlineData("pbkdf2-sha256$abc$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha256$1$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha256$999999999$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha256$600000$%%%$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2-sha256$600000$AAAAAAAAAAAAAAAAAAAAAA==")]
    public void A_malformed_stored_hash_fails_closed_without_throwing(string stored) =>
        TestHashers.Fast.Verify(Password, stored).ShouldBe(PasswordCheck.Failed);

    [Fact]
    public void A_tampered_hash_or_a_tampered_parameter_fails()
    {
        var stored = TestHashers.Fast.Hash(Password);
        var parts = stored.Split('$');

        TestHashers.Fast.Verify(Password, stored.Replace("m=1024", "m=2048", StringComparison.Ordinal)).ShouldBe(PasswordCheck.Failed);
        TestHashers.Fast.Verify(Password, string.Join('$', parts[..5]) + "$" + Convert.ToBase64String(new byte[32])).ShouldBe(PasswordCheck.Failed);
    }

    [Theory]
    [InlineData("Upper")]
    [InlineData("has$dollar")]
    [InlineData("")]
    public void A_key_id_that_would_break_the_format_is_refused(string id) =>
        Should.Throw<ArgumentException>(() => new PepperKeyRing(id, new Dictionary<string, byte[]> { [id] = new byte[32] }));

    [Fact]
    public void A_short_pepper_or_a_missing_current_key_is_refused()
    {
        Should.Throw<ArgumentException>(() => new PepperKeyRing("p1", new Dictionary<string, byte[]> { ["p1"] = new byte[16] }));
        Should.Throw<ArgumentException>(() => new PepperKeyRing("p2", new Dictionary<string, byte[]> { ["p1"] = new byte[32] }));
    }

    [Fact]
    public void The_key_ring_never_prints_a_secret() =>
        TestHashers.Ring.ToString().ShouldBe("PepperKeyRing(current=p1, keys=1)");
}

public sealed class PasswordUpgradeOnLoginTests
{
    private const string Email = "ana@example.com";
    private const string Password = "a long enough password";
    private static readonly AuthSettings Settings = new(new string('k', 48));

    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryEmailSender _outbox = new();
    private readonly InMemoryCustomerStore _store = new();

    private IdentityService Identity(PasswordHasher hasher) =>
        new(_store, new TokenIssuer(Settings, _clock), _clock, emailSender: _outbox, passwords: hasher);

    private async Task<Customer> StoredAsync() => (await _store.FindByEmailAsync(Email, CancellationToken.None))!;

    private async Task<Guid> SeedAsync(string passwordHash)
    {
        var id = await Identity(TestHashers.Fast).RegisterConfirmedAsync(_outbox, Email, Password);
        await _store.SaveAsync((await StoredAsync()) with { PasswordHash = passwordHash }, CancellationToken.None);
        return id;
    }

    [Fact]
    public async Task Registering_stores_an_argon2id_hash()
    {
        await Identity(TestHashers.Fast).RegisterConfirmedAsync(_outbox, Email, Password);

        (await StoredAsync()).PasswordHash.ShouldStartWith("argon2id$v=1$m=1024,t=1,p=1$k=p1$");
    }

    [Fact]
    public async Task A_legacy_pbkdf2_customer_signs_in_and_comes_out_with_an_argon2id_hash()
    {
        await SeedAsync(TestHashers.LegacyPbkdf2(Password));
        var identity = Identity(TestHashers.Fast);

        (await identity.LoginAsync(Email, Password, null, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        var upgraded = (await StoredAsync()).PasswordHash;
        upgraded.ShouldStartWith("argon2id$v=1$m=1024,t=1,p=1$k=p1$");
        TestHashers.Fast.Verify(Password, upgraded).ShouldBe(PasswordCheck.Valid);
        (await identity.LoginAsync(Email, Password, null, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        (await StoredAsync()).PasswordHash.ShouldBe(upgraded);
    }

    [Fact]
    public async Task A_wrong_password_on_a_legacy_hash_fails_and_keeps_the_hash()
    {
        var legacy = TestHashers.LegacyPbkdf2(Password);
        await SeedAsync(legacy);

        (await Identity(TestHashers.Fast).LoginAsync(Email, "wrong password here", null, CancellationToken.None)).Error.Code.ShouldBe("identity.invalid_credentials");
        (await StoredAsync()).PasswordHash.ShouldBe(legacy);
    }

    [Fact]
    public async Task Raising_the_parameters_rehashes_on_the_next_good_login()
    {
        await SeedAsync(TestHashers.Fast.Hash(Password));
        var stronger = new PasswordHasher(new Argon2Parameters(2048, 2, 1), TestHashers.Ring);

        (await Identity(stronger).LoginAsync(Email, Password, null, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        (await StoredAsync()).PasswordHash.ShouldStartWith("argon2id$v=1$m=2048,t=2,p=1$k=p1$");
    }

    [Fact]
    public async Task Rotating_the_pepper_rehashes_with_the_new_key_and_a_wrong_pepper_signs_nobody_in()
    {
        var keys = new Dictionary<string, byte[]>
        {
            ["p1"] = RandomNumberGenerator.GetBytes(32),
            ["p2"] = RandomNumberGenerator.GetBytes(32),
        };
        var before = new PasswordHasher(TestHashers.Cheap, new PepperKeyRing("p1", new Dictionary<string, byte[]> { ["p1"] = keys["p1"] }));
        await SeedAsync(before.Hash(Password));

        var wrongPepper = new PasswordHasher(TestHashers.Cheap, TestHashers.Peppers("p1", "p1"));
        (await Identity(wrongPepper).LoginAsync(Email, Password, null, CancellationToken.None)).IsFailure.ShouldBeTrue();
        await _store.SaveAsync((await StoredAsync()) with { FailedAttempts = 0 }, CancellationToken.None);

        (await Identity(new PasswordHasher(TestHashers.Cheap, new PepperKeyRing("p2", keys))).LoginAsync(Email, Password, null, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        (await StoredAsync()).PasswordHash.ShouldContain("$k=p2$");

        var onlyNewKey = new PasswordHasher(TestHashers.Cheap, new PepperKeyRing("p2", new Dictionary<string, byte[]> { ["p2"] = keys["p2"] }));
        (await Identity(onlyNewKey).LoginAsync(Email, Password, null, CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_good_password_without_the_required_totp_code_does_not_rehash_yet()
    {
        var legacy = TestHashers.LegacyPbkdf2(Password);
        var id = await SeedAsync(legacy);
        await _store.SaveAsync((await StoredAsync()) with { TotpEnabled = true, TotpSecret = Totp.NewSecret() }, CancellationToken.None);

        (await Identity(TestHashers.Fast).LoginAsync(Email, Password, null, CancellationToken.None)).Error.Code.ShouldBe("identity.totp_required");

        (await _store.GetAsync(id, CancellationToken.None))!.PasswordHash.ShouldBe(legacy);
    }

    [Fact]
    public async Task A_malformed_stored_hash_signs_nobody_in()
    {
        await SeedAsync("argon2id$v=1$m=1024,t=1,p=1$k=p1$garbage$garbage");

        (await Identity(TestHashers.Fast).LoginAsync(Email, Password, null, CancellationToken.None)).Error.Code.ShouldBe("identity.invalid_credentials");
    }
}
