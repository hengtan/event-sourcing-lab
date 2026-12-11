using System.Net;
using System.Net.Http.Json;
using Lab.Auth;
using Lab.Identity.Contracts;

namespace Lab.Identity.IntegrationTests;

public sealed class RevocationTests
{
    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";

    private static async Task<(string Email, SessionResponse Session)> SignedUpAsync(HttpClient identity, string? tenant = null)
    {
        var email = NewEmail();
        (await Harness.RegisterAsync(identity, email, tenant)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        return (email, await Harness.LoginAsync(identity, email));
    }

    private static Task<HttpResponseMessage> Logout(HttpClient identity, string token) =>
        identity.SendAsync(Harness.Authed(HttpMethod.Delete, "/sessions/current", token));

    private static Task<HttpResponseMessage> Me(HttpClient identity, string token) =>
        identity.SendAsync(Harness.Authed(HttpMethod.Get, "/me", token));

    [Fact]
    public async Task The_happy_path_still_works_a_fresh_login_reads_the_profile()
    {
        using var factory = Harness.IdentityFactory();
        using var identity = factory.CreateClient();
        var (email, session) = await SignedUpAsync(identity);

        var me = await Me(identity, session.AccessToken);

        me.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await me.Content.ReadFromJsonAsync<ProfileResponse>())!.Email.ShouldBe(email);
    }

    [Fact]
    public async Task Logout_requires_a_valid_token()
    {
        using var factory = Harness.IdentityFactory();
        using var identity = factory.CreateClient();

        (await identity.DeleteAsync("/sessions/current")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Logout(identity, "not-a-token")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var forged = new TokenIssuer(new AuthSettings(new string('x', 48)), TimeProvider.System).Issue(Guid.NewGuid().ToString(), LabRoles.Customer, TimeSpan.FromMinutes(5), "default").Value;
        (await Logout(identity, forged)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task After_logout_the_token_is_rejected_by_identity_and_a_second_logout_is_still_a_204()
    {
        using var factory = Harness.IdentityFactory();
        using var identity = factory.CreateClient();
        var (_, session) = await SignedUpAsync(identity);
        (await Me(identity, session.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await Logout(identity, session.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await Me(identity, session.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Logout(identity, session.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Me(identity, session.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Logout_revokes_only_the_current_token_a_new_login_of_the_same_customer_keeps_working()
    {
        using var factory = Harness.IdentityFactory();
        using var identity = factory.CreateClient();
        var (email, first) = await SignedUpAsync(identity);
        var second = await Harness.LoginAsync(identity, email);

        (await Logout(identity, first.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await Me(identity, first.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Me(identity, second.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task One_customer_cannot_revoke_another_customers_session_even_across_tenants()
    {
        using var factory = Harness.IdentityFactory();
        using var identity = factory.CreateClient();
        var (_, ana) = await SignedUpAsync(identity, "default");
        var (_, bob) = await SignedUpAsync(identity, "uk");

        (await Logout(identity, ana.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await Me(identity, ana.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var bobMe = await Me(identity, bob.AccessToken);
        bobMe.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await bobMe.Content.ReadFromJsonAsync<ProfileResponse>())!.TenantId.ShouldBe("uk");
    }

    [Fact]
    public async Task A_revoked_token_is_rejected_by_accounts_when_both_services_share_the_revocation_list()
    {
        var shared = new InMemoryTokenRevocationStore(TimeProvider.System);
        using var identityFactory = Harness.IdentityFactory(revocations: shared);
        using var accountsFactory = Harness.AccountsFactory(shared);
        using var identity = identityFactory.CreateClient();
        using var accountsClient = accountsFactory.CreateClient();
        var (_, session) = await SignedUpAsync(identity);

        HttpRequestMessage ListAccounts() => Harness.Authed(HttpMethod.Get, "/accounts", session.AccessToken);

        (await accountsClient.SendAsync(ListAccounts())).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Logout(identity, session.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await accountsClient.SendAsync(ListAccounts())).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Without_a_shared_list_accounts_keeps_honoring_the_token_until_it_expires_which_is_the_documented_limit()
    {
        using var identityFactory = Harness.IdentityFactory();
        using var accountsFactory = Harness.AccountsFactory(new InMemoryTokenRevocationStore(TimeProvider.System));
        using var identity = identityFactory.CreateClient();
        using var accountsClient = accountsFactory.CreateClient();
        var (_, session) = await SignedUpAsync(identity);

        (await Logout(identity, session.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await accountsClient.SendAsync(Harness.Authed(HttpMethod.Get, "/accounts", session.AccessToken))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_revocation_does_not_touch_service_tokens_or_other_customers_tokens_in_accounts()
    {
        var shared = new InMemoryTokenRevocationStore(TimeProvider.System);
        using var identityFactory = Harness.IdentityFactory(revocations: shared);
        using var accountsFactory = Harness.AccountsFactory(shared);
        using var identity = identityFactory.CreateClient();
        using var accountsClient = accountsFactory.CreateClient();
        var (_, ana) = await SignedUpAsync(identity);
        var (_, bob) = await SignedUpAsync(identity);
        var service = new TokenIssuer(new AuthSettings(Harness.SigningKey), TimeProvider.System).Issue("transfers", LabRoles.Service, TimeSpan.FromMinutes(5)).Value;

        await Logout(identity, ana.AccessToken);

        (await accountsClient.SendAsync(Harness.Authed(HttpMethod.Get, "/accounts", bob.AccessToken))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await accountsClient.SendAsync(Harness.Authed(HttpMethod.Get, "/accounts", service))).StatusCode.ShouldNotBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task When_the_revocation_list_is_unavailable_the_token_is_not_trusted()
    {
        using var identityFactory = Harness.IdentityFactory(revocations: new BrokenStore());
        using var identity = identityFactory.CreateClient();
        var email = NewEmail();
        await Harness.RegisterAsync(identity, email);
        var session = await Harness.LoginAsync(identity, email);

        (await Me(identity, session.AccessToken)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private sealed class BrokenStore : ITokenRevocationStore
    {
        public Task RevokeAsync(string tokenId, DateTimeOffset expiresAt, CancellationToken ct) => throw new InvalidOperationException("down");

        public Task<bool> IsRevokedAsync(string tokenId, CancellationToken ct) => throw new InvalidOperationException("down");
    }

    [Fact]
    public async Task The_session_length_follows_configuration()
    {
        using var factory = Harness.IdentityFactory(new() { ["Auth:SessionMinutes"] = "7" });
        using var identity = factory.CreateClient();

        var (_, session) = await SignedUpAsync(identity);

        session.ExpiresInSeconds.ShouldBe(420);
    }
}
