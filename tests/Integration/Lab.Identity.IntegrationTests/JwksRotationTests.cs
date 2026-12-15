extern alias accounts;

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lab.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using AccountsProgram = accounts::Program;

namespace Lab.Identity.IntegrationTests;

internal sealed class SwitchableJwksHandler : HttpMessageHandler
{
    private int _calls;

    public HttpMessageHandler? Target { get; set; }

    public int Calls => Volatile.Read(ref _calls);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        using var invoker = new HttpMessageInvoker(Target ?? throw new InvalidOperationException("No identity behind the JWKS."), disposeHandler: false);
        return invoker.SendAsync(request, cancellationToken);
    }
}

public sealed class JwksRotationTests
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);

    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";

    private static string Keys(params Es256Key[] keys) => string.Join(',', keys.Select(k => $"{k.KeyId}:{Es256KeyRing.ExportPkcs8(k)}"));

    private static WebApplicationFactory<Program> Identity(string active, params Es256Key[] keys) =>
        Harness.IdentityFactory(new()
        {
            [Es256KeyRing.KeysSetting] = Keys(keys),
            [Es256KeyRing.ActiveKidSetting] = active,
        });

    private static WebApplicationFactory<AccountsProgram> Accounts(SwitchableJwksHandler jwks, TimeProvider clock, string? sharedKeyRoles = null) =>
        new WebApplicationFactory<AccountsProgram>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:SigningKey", Harness.SigningKey);
            if (sharedKeyRoles is not null)
            {
                b.UseSetting(AuthExtensions.SharedKeyRolesSetting, sharedKeyRoles);
            }

            b.UseSetting(AuthExtensions.JwksUrlSetting, "http://identity.test" + AuthExtensions.JwksPath);
            b.UseSetting("Auth:Jwks:CacheSeconds", ((int)CacheLifetime.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture));
            b.UseSetting("Auth:Jwks:MinRefreshSeconds", "1");
            b.ConfigureServices(services =>
            {
                services.RemoveAll<ITokenRevocationStore>();
                services.AddSingleton<ITokenRevocationStore>(new InMemoryTokenRevocationStore(TimeProvider.System));
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(clock);
                services.AddHttpClient(HttpJwksSource.ClientName).ConfigurePrimaryHttpMessageHandler(() => jwks);
            });
        });

    private static void Point(SwitchableJwksHandler jwks, WebApplicationFactory<Program> identity) => jwks.Target = identity.Server.CreateHandler();

    private static async Task<string> TokenFromAsync(WebApplicationFactory<Program> identity)
    {
        using var client = identity.CreateClient();
        var email = NewEmail();
        await Harness.RegisterConfirmedAsync(client, email);
        return (await Harness.LoginAsync(client, email)).AccessToken;
    }

    private static async Task<HttpStatusCode> ListAccountsAsync(HttpClient accounts, string token) =>
        (await accounts.SendAsync(Harness.Authed(HttpMethod.Get, "/accounts", token))).StatusCode;

    private static string Unsigned(object header, object payload) =>
        $"{Base64UrlEncoder.Encode(JsonSerializer.Serialize(header))}.{Base64UrlEncoder.Encode(JsonSerializer.Serialize(payload))}";

    private static Dictionary<string, object> CustomerClaims() => Claims(LabRoles.Customer);

    private static Dictionary<string, object> Claims(object role)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return new Dictionary<string, object>
        {
            ["sub"] = Guid.NewGuid().ToString(),
            ["role"] = role,
            ["iss"] = "lab-identity",
            ["aud"] = "lab",
            ["iat"] = now,
            ["nbf"] = now,
            ["exp"] = now + 300,
            ["jti"] = Guid.NewGuid().ToString("N"),
        };
    }

    private static string Hs256(string kid, byte[] secret) => Hs256(new { alg = "HS256", typ = "JWT", kid }, CustomerClaims(), secret);

    private static string Hs256(object header, object payload, byte[] secret)
    {
        var body = Unsigned(header, payload);
        return $"{body}.{Base64UrlEncoder.Encode(HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes(body)))}";
    }

    private static string SharedKeyToken(object role) =>
        Hs256(new { alg = "HS256", typ = "JWT" }, Claims(role), Encoding.UTF8.GetBytes(Harness.SigningKey));

    [Fact]
    public async Task Identity_publishes_every_ring_key_signs_with_the_active_kid_and_still_honors_its_own_tokens()
    {
        var a = Es256KeyRing.Generate("a1");
        var b = Es256KeyRing.Generate("b2");
        using var identity = Identity("a1", a, b);
        using var client = identity.CreateClient();

        var response = await client.GetAsync(AuthExtensions.JwksPath);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl!.Public.ShouldBeTrue();
        var json = await response.Content.ReadAsStringAsync();
        json.ShouldNotContain("\"d\"");
        JwksKeyCache.Parse(json).Keys.ShouldBe(["a1", "b2"], ignoreOrder: true);

        var email = NewEmail();
        await Harness.RegisterConfirmedAsync(client, email);
        var token = (await Harness.LoginAsync(client, email)).AccessToken;
        var jwt = new JsonWebToken(token);
        jwt.Alg.ShouldBe(SecurityAlgorithms.EcdsaSha256);
        jwt.Kid.ShouldBe("a1");
        (await client.SendAsync(Harness.Authed(HttpMethod.Get, "/me", token))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.SendAsync(Harness.Authed(HttpMethod.Delete, "/sessions/current", token))).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.SendAsync(Harness.Authed(HttpMethod.Get, "/me", token))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Without_a_ring_identity_publishes_no_jwks_and_keeps_signing_hs256()
    {
        using var identity = Harness.IdentityFactory();
        using var client = identity.CreateClient();

        (await client.GetAsync(AuthExtensions.JwksPath)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        new JsonWebToken(await TokenFromAsync(identity)).Alg.ShouldBe(SecurityAlgorithms.HmacSha256);
    }

    [Fact]
    public async Task Rotation_publish_switch_retire_never_refuses_a_live_token_and_ends_refusing_the_retired_key()
    {
        var a = Es256KeyRing.Generate("a1");
        var b = Es256KeyRing.Generate("b2");
        using var onlyA = Identity("a1", a);
        using var published = Identity("a1", a, b);
        using var switched = Identity("b2", a, b);
        using var retired = Identity("b2", b);
        var jwks = new SwitchableJwksHandler();
        var clock = new TestClock();
        using var accountsFactory = Accounts(jwks, clock);
        using var accounts = accountsFactory.CreateClient();
        var statuses = new List<HttpStatusCode>();

        Point(jwks, onlyA);
        var tokenA = await TokenFromAsync(onlyA);
        statuses.Add(await ListAccountsAsync(accounts, tokenA));

        Point(jwks, published);
        clock.Advance(CacheLifetime);
        statuses.Add(await ListAccountsAsync(accounts, tokenA));
        var fetchesBeforeSwitch = jwks.Calls;

        Point(jwks, switched);
        var tokenB = await TokenFromAsync(switched);
        new JsonWebToken(tokenB).Kid.ShouldBe("b2");
        statuses.Add(await ListAccountsAsync(accounts, tokenB));
        statuses.Add(await ListAccountsAsync(accounts, tokenA));
        jwks.Calls.ShouldBe(fetchesBeforeSwitch);

        statuses.ShouldAllBe(s => s == HttpStatusCode.OK);

        Point(jwks, retired);
        clock.Advance(CacheLifetime);
        (await ListAccountsAsync(accounts, tokenB)).ShouldBe(HttpStatusCode.OK);
        (await ListAccountsAsync(accounts, tokenA)).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task An_unknown_kid_makes_the_validator_refetch_the_jwks_once_and_accept_the_new_key()
    {
        var a = Es256KeyRing.Generate("a1");
        var b = Es256KeyRing.Generate("b2");
        using var onlyA = Identity("a1", a);
        using var skippedPublish = Identity("b2", a, b);
        var jwks = new SwitchableJwksHandler();
        var clock = new TestClock();
        using var accountsFactory = Accounts(jwks, clock);
        using var accounts = accountsFactory.CreateClient();

        Point(jwks, onlyA);
        (await ListAccountsAsync(accounts, await TokenFromAsync(onlyA))).ShouldBe(HttpStatusCode.OK);
        jwks.Calls.ShouldBe(1);

        Point(jwks, skippedPublish);
        var tokenB = await TokenFromAsync(skippedPublish);
        clock.Advance(TimeSpan.FromSeconds(2));
        (await ListAccountsAsync(accounts, tokenB)).ShouldBe(HttpStatusCode.OK);
        jwks.Calls.ShouldBe(2);

        var stranger = Es256KeyRing.Generate("zz9");
        var forged = new TokenIssuer(new AuthSettings(Harness.SigningKey), TimeProvider.System, new Es256KeyRing([stranger], "zz9"))
            .Issue(Guid.NewGuid().ToString(), LabRoles.Customer, TimeSpan.FromMinutes(5)).Value;
        (await ListAccountsAsync(accounts, forged)).ShouldBe(HttpStatusCode.Unauthorized);
        (await ListAccountsAsync(accounts, forged)).ShouldBe(HttpStatusCode.Unauthorized);
        jwks.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task A_token_signed_with_a_retired_key_is_refused_by_a_validator_that_never_saw_that_key()
    {
        var a = Es256KeyRing.Generate("a1");
        var b = Es256KeyRing.Generate("b2");
        using var beforeRetire = Identity("a1", a, b);
        using var retired = Identity("b2", b);
        var tokenA = await TokenFromAsync(beforeRetire);
        var jwks = new SwitchableJwksHandler();
        using var accountsFactory = Accounts(jwks, new TestClock());
        using var accounts = accountsFactory.CreateClient();
        Point(jwks, retired);

        (await ListAccountsAsync(accounts, tokenA)).ShouldBe(HttpStatusCode.Unauthorized);
        (await ListAccountsAsync(accounts, await TokenFromAsync(retired))).ShouldBe(HttpStatusCode.OK);
        using var identity = retired.CreateClient();
        (await identity.SendAsync(Harness.Authed(HttpMethod.Get, "/me", tokenA))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Hs256_signed_with_the_public_key_none_and_a_shared_key_customer_token_are_all_refused()
    {
        var a = Es256KeyRing.Generate("a1");
        using var identityFactory = Identity("a1", a);
        var jwks = new SwitchableJwksHandler();
        using var accountsFactory = Accounts(jwks, new TestClock());
        using var accounts = accountsFactory.CreateClient();
        using var identity = identityFactory.CreateClient();
        Point(jwks, identityFactory);
        (await ListAccountsAsync(accounts, await TokenFromAsync(identityFactory))).ShouldBe(HttpStatusCode.OK);

        var jwksJson = await identity.GetStringAsync(AuthExtensions.JwksPath);
        var publicKey = a.PrivateKey.ECDsa;
        var secrets = new[]
        {
            Encoding.UTF8.GetBytes(jwksJson),
            publicKey.ExportSubjectPublicKeyInfo(),
            Encoding.ASCII.GetBytes(publicKey.ExportSubjectPublicKeyInfoPem()),
        };
        var attacks = secrets.Select(s => Hs256("a1", s)).ToList();
        attacks.Add(Unsigned(new { alg = "none", typ = "JWT", kid = "a1" }, CustomerClaims()) + ".");
        attacks.Add(new TokenIssuer(new AuthSettings(Harness.SigningKey), TimeProvider.System)
            .Issue(Guid.NewGuid().ToString(), LabRoles.Customer, TimeSpan.FromMinutes(5)).Value);

        foreach (var attack in attacks)
        {
            (await ListAccountsAsync(accounts, attack)).ShouldBe(HttpStatusCode.Unauthorized);
            (await identity.SendAsync(Harness.Authed(HttpMethod.Get, "/me", attack))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        var service = new TokenIssuer(new AuthSettings(Harness.SigningKey), TimeProvider.System).Issue("transfers", LabRoles.Service, TimeSpan.FromMinutes(5)).Value;
        (await ListAccountsAsync(accounts, service)).ShouldNotBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_shared_key_token_that_adds_any_other_role_to_service_is_refused()
    {
        var a = Es256KeyRing.Generate("a1");
        using var identityFactory = Identity("a1", a);
        var jwks = new SwitchableJwksHandler();
        using var accountsFactory = Accounts(jwks, new TestClock());
        using var accounts = accountsFactory.CreateClient();
        Point(jwks, identityFactory);

        (await ListAccountsAsync(accounts, SharedKeyToken(LabRoles.Service))).ShouldNotBe(HttpStatusCode.Unauthorized);
        foreach (var extra in new[] { LabRoles.Admin, LabRoles.Operator, LabRoles.Customer })
        {
            (await ListAccountsAsync(accounts, SharedKeyToken(new[] { LabRoles.Service, extra }))).ShouldBe(HttpStatusCode.Unauthorized, extra);
        }
    }

    [Fact]
    public async Task Operator_tokens_from_the_shared_key_pass_only_where_the_host_admits_them()
    {
        var a = Es256KeyRing.Generate("a1");
        using var identityFactory = Identity("a1", a);
        var jwks = new SwitchableJwksHandler();
        Point(jwks, identityFactory);
        using var strictFactory = Accounts(jwks, new TestClock());
        using var strict = strictFactory.CreateClient();
        using var admittingFactory = Accounts(jwks, new TestClock(), $"{LabRoles.Service},{LabRoles.Operator}");
        using var admitting = admittingFactory.CreateClient();
        var operatorToken = SharedKeyToken(LabRoles.Operator);

        (await ListAccountsAsync(strict, operatorToken)).ShouldBe(HttpStatusCode.Unauthorized);
        (await ListAccountsAsync(admitting, operatorToken)).ShouldNotBe(HttpStatusCode.Unauthorized);
        (await ListAccountsAsync(admitting, SharedKeyToken(LabRoles.Admin))).ShouldBe(HttpStatusCode.Unauthorized);
        (await ListAccountsAsync(admitting, SharedKeyToken(LabRoles.Customer))).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("customer")]
    [InlineData("admin")]
    [InlineData("service,admin")]
    [InlineData(",")]
    public void A_shared_key_role_list_beyond_service_and_operator_stops_the_host(string roles)
    {
        var jwks = new SwitchableJwksHandler();
        using var factory = Accounts(jwks, new TestClock(), roles);

        Should.Throw<InvalidOperationException>(() => factory.CreateClient()).Message.ShouldContain(AuthExtensions.SharedKeyRolesSetting);
    }

    [Fact]
    public async Task A_bearer_whose_header_is_not_json_is_a_401_and_never_a_server_error()
    {
        var a = Es256KeyRing.Generate("a1");
        using var identityFactory = Identity("a1", a);
        var jwks = new SwitchableJwksHandler();
        using var accountsFactory = Accounts(jwks, new TestClock());
        using var accounts = accountsFactory.CreateClient();
        using var identity = identityFactory.CreateClient();
        Point(jwks, identityFactory);
        var garbage = $"{Base64UrlEncoder.Encode("not json")}.{Base64UrlEncoder.Encode("{}")}.c2ln";

        (await ListAccountsAsync(accounts, garbage)).ShouldBe(HttpStatusCode.Unauthorized);
        (await identity.SendAsync(Harness.Authed(HttpMethod.Get, "/me", garbage))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
