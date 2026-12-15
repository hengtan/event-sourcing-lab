using System.Text.Json;
using Lab.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Lab.BuildingBlocks.Tests;

public sealed class Es256JwksTests
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FakeSource(Func<string> document) : IJwksSource
    {
        public Func<string> Document { get; set; } = document;

        public int Calls { get; private set; }

        public Task<string> FetchAsync(CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Document());
        }
    }

    private static readonly JwksCacheOptions Options = new(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30));

    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));

    private static Es256KeyRing Ring(string active, params Es256Key[] keys) => new(keys, active);

    private JwksKeyCache Cache(IJwksSource source) => new(source, _clock, Options, NullLogger<JwksKeyCache>.Instance);

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void The_ring_reads_kid_and_pkcs8_pairs_and_signs_with_the_active_kid()
    {
        var a = Es256KeyRing.Generate("a1");
        var b = Es256KeyRing.Generate("b2");
        var ring = Es256KeyRing.From(Config(
            (Es256KeyRing.KeysSetting, $"a1:{Es256KeyRing.ExportPkcs8(a)}, b2:{Es256KeyRing.ExportPkcs8(b)}"),
            (Es256KeyRing.ActiveKidSetting, "b2")))!;

        ring.Active.KeyId.ShouldBe("b2");
        ring.Published.Select(k => k.KeyId).ShouldBe(["a1", "b2"], ignoreOrder: true);
        var token = new TokenIssuer(new AuthSettings(new string('k', 48)), _clock, ring).Issue("c1", LabRoles.Customer, TimeSpan.FromMinutes(5));
        var jwt = new JsonWebToken(token.Value);
        jwt.Alg.ShouldBe(SecurityAlgorithms.EcdsaSha256);
        jwt.Kid.ShouldBe("b2");
    }

    [Fact]
    public void Without_an_active_kid_the_first_key_signs_and_without_keys_there_is_no_ring()
    {
        var a = Es256KeyRing.Generate("first");
        Es256KeyRing.From(Config((Es256KeyRing.KeysSetting, $"first:{Es256KeyRing.ExportPkcs8(a)}")))!.Active.KeyId.ShouldBe("first");
        Es256KeyRing.From(Config()).ShouldBeNull();
        var shared = new TokenIssuer(new AuthSettings(new string('k', 48)), _clock).Issue("c1", LabRoles.Customer, TimeSpan.FromMinutes(5));
        new JsonWebToken(shared.Value).Alg.ShouldBe(SecurityAlgorithms.HmacSha256);
    }

    [Theory]
    [InlineData("missing-colon")]
    [InlineData("a1:not-base64!")]
    [InlineData("bad kid:AAAA")]
    public void A_malformed_ring_refuses_to_start(string keys) =>
        Should.Throw<InvalidOperationException>(() => Es256KeyRing.From(Config((Es256KeyRing.KeysSetting, keys))));

    [Fact]
    public void An_active_kid_outside_the_ring_or_a_repeated_kid_refuses_to_start()
    {
        var a = Es256KeyRing.Generate("a1");
        Should.Throw<InvalidOperationException>(() => Es256KeyRing.From(Config(
            (Es256KeyRing.KeysSetting, $"a1:{Es256KeyRing.ExportPkcs8(a)}"), (Es256KeyRing.ActiveKidSetting, "zz"))));
        Should.Throw<InvalidOperationException>(() => Ring("a1", a, Es256KeyRing.Generate("a1")));
    }

    [Fact]
    public void A_key_on_another_curve_refuses_to_start()
    {
        using var p384 = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP384);
        Should.Throw<InvalidOperationException>(() => Es256KeyRing.From(Config(
            (Es256KeyRing.KeysSetting, $"big:{Convert.ToBase64String(p384.ExportPkcs8PrivateKey())}"))));
    }

    [Fact]
    public void The_jwks_publishes_every_key_and_never_the_private_scalar()
    {
        var ring = Ring("a1", Es256KeyRing.Generate("a1"), Es256KeyRing.Generate("b2"));

        using var json = JsonDocument.Parse(ring.JwksJson());
        var keys = json.RootElement.GetProperty("keys").EnumerateArray().ToList();
        keys.Select(k => k.GetProperty("kid").GetString()).ShouldBe(["a1", "b2"], ignoreOrder: true);
        keys.ShouldAllBe(k => k.GetProperty("kty").GetString() == "EC" && k.GetProperty("alg").GetString() == "ES256" && k.GetProperty("crv").GetString() == "P-256");
        keys.Count(k => k.TryGetProperty("d", out var _)).ShouldBe(0);
        JwksKeyCache.Parse(ring.JwksJson()).Keys.ShouldBe(["a1", "b2"], ignoreOrder: true);
    }

    [Fact]
    public void Parsing_keeps_only_p256_signing_keys_for_es256()
    {
        var good = JsonDocument.Parse(Ring("ok", Es256KeyRing.Generate("ok")).JwksJson()).RootElement.GetProperty("keys")[0];
        string With(string field, string value)
        {
            var copy = JsonSerializer.Deserialize<Dictionary<string, string>>(good.GetRawText())!;
            copy[field] = value;
            copy["kid"] = $"k-{field}";
            return JsonSerializer.Serialize(copy);
        }

        var document = $$"""{"keys":[{{good.GetRawText()}},{{With("kty", "RSA")}},{{With("alg", "HS256")}},{{With("use", "enc")}},{{With("crv", "P-384")}},{{With("x", "AAAA")}},{"kty":"oct","k":"c2VjcmV0","kid":"sym"}]}""";

        JwksKeyCache.Parse(document).Keys.ShouldBe(["ok"]);
    }

    [Fact]
    public async Task An_unknown_kid_triggers_a_refetch_that_finds_the_new_key()
    {
        var a = Es256KeyRing.Generate("a1");
        var b = Es256KeyRing.Generate("b2");
        var source = new FakeSource(() => Ring("a1", a).JwksJson());
        using var cache = Cache(source);
        await cache.EnsureAsync("a1", CancellationToken.None);
        cache.Find("b2").ShouldBeEmpty();

        source.Document = () => Ring("b2", a, b).JwksJson();
        _clock.Advance(Options.MinimumRefreshInterval);
        await cache.EnsureAsync("b2", CancellationToken.None);

        cache.Find("b2").ShouldHaveSingleItem().KeyId.ShouldBe("b2");
        source.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task Made_up_kids_cost_at_most_one_fetch_per_minimum_interval()
    {
        var source = new FakeSource(() => Ring("a1", Es256KeyRing.Generate("a1")).JwksJson());
        using var cache = Cache(source);
        await cache.EnsureAsync("a1", CancellationToken.None);

        for (var i = 0; i < 100; i++)
        {
            await cache.EnsureAsync($"junk-{i}", CancellationToken.None);
            _clock.Advance(TimeSpan.FromMilliseconds(100));
        }

        source.Calls.ShouldBe(1);
        _clock.Advance(Options.MinimumRefreshInterval);
        await cache.EnsureAsync("junk-again", CancellationToken.None);
        source.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task A_known_kid_is_served_from_memory_until_the_copy_expires_and_then_a_retired_key_disappears()
    {
        var a = Es256KeyRing.Generate("a1");
        var b = Es256KeyRing.Generate("b2");
        var source = new FakeSource(() => Ring("b2", a, b).JwksJson());
        using var cache = Cache(source);
        await cache.EnsureAsync("a1", CancellationToken.None);

        source.Document = () => Ring("b2", b).JwksJson();
        _clock.Advance(Options.Lifetime - TimeSpan.FromSeconds(1));
        await cache.EnsureAsync("a1", CancellationToken.None);
        cache.Find("a1").ShouldNotBeEmpty();
        source.Calls.ShouldBe(1);

        _clock.Advance(TimeSpan.FromSeconds(1));
        await cache.EnsureAsync("a1", CancellationToken.None);
        cache.Find("a1").ShouldBeEmpty();
        cache.Find("b2").ShouldNotBeEmpty();
    }

    [Fact]
    public async Task A_failed_fetch_keeps_the_cached_keys_and_with_nothing_cached_nothing_validates()
    {
        var a = Es256KeyRing.Generate("a1");
        var up = true;
        var source = new FakeSource(() => up ? Ring("a1", a).JwksJson() : throw new HttpRequestException("down"));
        using var cache = Cache(source);
        await cache.EnsureAsync("a1", CancellationToken.None);

        up = false;
        _clock.Advance(Options.Lifetime);
        await cache.EnsureAsync("a1", CancellationToken.None);
        cache.Find("a1").ShouldNotBeEmpty();

        using var cold = Cache(new FakeSource(() => throw new HttpRequestException("down")));
        await cold.EnsureAsync("a1", CancellationToken.None);
        cold.Find("a1").ShouldBeEmpty();
    }
}
