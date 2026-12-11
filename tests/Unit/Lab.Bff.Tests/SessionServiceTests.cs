using Lab.Bff;

namespace Lab.Bff.Tests;

public sealed class SessionServiceTests
{
    [Fact]
    public async Task Login_stores_a_session_under_an_opaque_256_bit_id_that_carries_no_token()
    {
        var rig = new Rig();

        var session = await rig.SignInAsync();

        SessionService.LooksLikeSessionId(session.Id).ShouldBeTrue();
        Convert.FromBase64String(session.Id.Replace('-', '+').Replace('_', '/') + "=").Length.ShouldBe(32);
        session.Id.ShouldNotContain("access-secret");
        session.Id.ShouldNotContain("refresh-secret");
        (await rig.Store.GetAsync(session.Id, CancellationToken.None))!.AccessToken.ShouldBe("access-secret-1");
        rig.Identity.LastClientAddress.ShouldBe("203.0.113.9");
    }

    [Fact]
    public async Task Every_login_gets_a_fresh_id_and_the_session_it_replaces_is_deleted()
    {
        var rig = new Rig();
        var first = await rig.SignInAsync();

        var second = await rig.SignInAsync(replacing: first.Id);

        second.Id.ShouldNotBe(first.Id);
        (await rig.Store.GetAsync(first.Id, CancellationToken.None)).ShouldBeNull();
        (await rig.Service.ResolveAsync(first.Id, CancellationToken.None)).Error.Code.ShouldBe(SessionService.ExpiredCode);
        (await rig.Service.ResolveAsync(second.Id, CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_refused_login_creates_nothing_and_hands_the_refusal_back()
    {
        var rig = new Rig();
        rig.Identity.LoginReply = LoginOutcome.Refused(new IdentityRefusal(401, "{\"title\":\"identity.invalid_credentials\"}", null));

        var login = await rig.Service.LoginAsync("a@b.c", "x", null, null, null, CancellationToken.None);

        login.Session.ShouldBeNull();
        login.Refusal!.Status.ShouldBe(401);
        rig.Store.Count.ShouldBe(0);
    }

    [Fact]
    public async Task The_session_never_outlives_the_refresh_family_nor_the_absolute_limit()
    {
        var rig = new Rig();
        rig.Identity.RefreshSeconds = 3600;

        var session = await rig.SignInAsync();

        session.ExpiresAt.ShouldBe(rig.Clock.Start.AddHours(1));

        var rig2 = new Rig();
        rig2.Identity.RefreshSeconds = 30 * 3600;
        (await rig2.SignInAsync()).ExpiresAt.ShouldBe(rig2.Clock.Start.AddHours(8));
    }

    [Fact]
    public async Task A_renewal_never_extends_the_session_past_its_original_limit()
    {
        var rig = new Rig();
        var session = await rig.SignInAsync();
        rig.Clock.Advance(TimeSpan.FromMinutes(4.8));

        var renewed = await rig.Service.EnsureFreshAsync(session, null, null, CancellationToken.None);

        renewed.Value.ExpiresAt.ShouldBe(session.ExpiresAt);
        renewed.Value.AccessToken.ShouldBe("access-secret-2");
        renewed.Value.RefreshToken.ShouldBe("refresh-secret-2");
        renewed.Value.Version.ShouldBe(2);
    }

    [Fact]
    public async Task A_token_with_plenty_of_life_is_not_renewed()
    {
        var rig = new Rig();
        var session = await rig.SignInAsync();

        var same = await rig.Service.EnsureFreshAsync(session, null, null, CancellationToken.None);

        same.Value.AccessToken.ShouldBe(session.AccessToken);
        rig.Identity.RefreshCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Many_concurrent_requests_on_an_expiring_token_share_one_renewal()
    {
        var rig = new Rig();
        rig.Identity.RefreshDelay = TimeSpan.FromMilliseconds(150);
        var session = await rig.SignInAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(290));

        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(() => rig.Service.EnsureFreshAsync(session, null, null, CancellationToken.None))));

        rig.Identity.RefreshCalls.ShouldBe(1);
        results.ShouldAllBe(r => r.IsSuccess && r.Value.AccessToken == "access-secret-2");
        rig.Identity.RefreshTokensSeen.Single().ShouldBe("refresh-secret-1");
    }

    [Fact]
    public async Task Concurrent_requests_that_all_saw_the_same_rejected_token_share_one_forced_renewal()
    {
        var rig = new Rig();
        rig.Identity.RefreshDelay = TimeSpan.FromMilliseconds(100);
        var session = await rig.SignInAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 25).Select(_ => Task.Run(() => rig.Service.EnsureFreshAsync(session, session.AccessToken, null, CancellationToken.None))));

        rig.Identity.RefreshCalls.ShouldBe(1);
        results.ShouldAllBe(r => r.IsSuccess && r.Value.AccessToken == "access-secret-2");
    }

    [Fact]
    public async Task A_rejected_refresh_ends_the_session_and_every_later_request_gets_session_expired()
    {
        var rig = new Rig();
        var session = await rig.SignInAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(290));
        rig.Identity.NextVerdict = RefreshVerdict.Rejected;

        var outcome = await rig.Service.EnsureFreshAsync(session, null, null, CancellationToken.None);

        outcome.Error.Code.ShouldBe(SessionService.ExpiredCode);
        (await rig.Store.GetAsync(session.Id, CancellationToken.None)).ShouldBeNull();
        (await rig.Service.ResolveAsync(session.Id, CancellationToken.None)).Error.Code.ShouldBe(SessionService.ExpiredCode);
    }

    [Fact]
    public async Task While_identity_is_down_a_token_that_still_works_keeps_working_but_an_expired_one_does_not()
    {
        var rig = new Rig();
        var session = await rig.SignInAsync();
        rig.Identity.NextVerdict = RefreshVerdict.Unavailable;
        rig.Clock.Advance(TimeSpan.FromSeconds(290));

        var stillValid = await rig.Service.EnsureFreshAsync(session, null, null, CancellationToken.None);
        stillValid.IsSuccess.ShouldBeTrue();
        stillValid.Value.AccessToken.ShouldBe(session.AccessToken);

        rig.Clock.Advance(TimeSpan.FromSeconds(20));
        var expired = await rig.Service.EnsureFreshAsync(session, null, null, CancellationToken.None);
        expired.Error.Code.ShouldBe(SessionService.IdentityUnavailableCode);
        (await rig.Store.GetAsync(session.Id, CancellationToken.None)).ShouldNotBeNull();
    }

    [Fact]
    public async Task A_forced_renewal_after_an_upstream_401_is_not_softened_by_a_still_valid_clock()
    {
        var rig = new Rig();
        var session = await rig.SignInAsync();
        rig.Identity.NextVerdict = RefreshVerdict.Unavailable;

        var outcome = await rig.Service.EnsureFreshAsync(session, session.AccessToken, null, CancellationToken.None);

        outcome.Error.Code.ShouldBe(SessionService.IdentityUnavailableCode);
    }

    [Fact]
    public async Task A_session_idle_longer_than_the_limit_is_gone()
    {
        var rig = new Rig();
        var session = await rig.SignInAsync();

        rig.Clock.Advance(TimeSpan.FromMinutes(14));
        (await rig.Service.ResolveAsync(session.Id, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        rig.Clock.Advance(TimeSpan.FromMinutes(16));
        (await rig.Service.ResolveAsync(session.Id, CancellationToken.None)).Error.Code.ShouldBe(SessionService.ExpiredCode);
    }

    [Fact]
    public async Task Activity_keeps_the_session_alive_until_the_absolute_limit_and_not_beyond()
    {
        var rig = new Rig();
        rig.Identity.AccessSeconds = 36_000;
        var session = await rig.SignInAsync();

        for (var i = 0; i < 34; i++)
        {
            rig.Clock.Advance(TimeSpan.FromMinutes(14));
            (await rig.Service.ResolveAsync(session.Id, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        }

        rig.Clock.Advance(TimeSpan.FromMinutes(14));
        (await rig.Service.ResolveAsync(session.Id, CancellationToken.None)).Error.Code.ShouldBe(SessionService.ExpiredCode);
    }

    [Fact]
    public async Task No_cookie_is_session_required_and_an_unknown_or_malformed_id_is_session_expired()
    {
        var rig = new Rig();

        (await rig.Service.ResolveAsync(null, CancellationToken.None)).Error.Code.ShouldBe(SessionService.RequiredCode);
        (await rig.Service.ResolveAsync("", CancellationToken.None)).Error.Code.ShouldBe(SessionService.ExpiredCode);
        (await rig.Service.ResolveAsync("short", CancellationToken.None)).Error.Code.ShouldBe(SessionService.ExpiredCode);
        (await rig.Service.ResolveAsync(SessionService.NewSessionId(), CancellationToken.None)).Error.Code.ShouldBe(SessionService.ExpiredCode);
    }

    [Fact]
    public async Task Logout_revokes_the_current_tokens_at_identity_and_deletes_the_session()
    {
        var rig = new Rig();
        var session = await rig.SignInAsync();

        await rig.Service.LogoutAsync(session, null, CancellationToken.None);

        rig.Identity.Revoked.Single().ShouldBe(("access-secret-1", "refresh-secret-1"));
        (await rig.Service.ResolveAsync(session.Id, CancellationToken.None)).Error.Code.ShouldBe(SessionService.ExpiredCode);
    }

    [Fact]
    public async Task Logout_with_an_expiring_token_renews_first_so_identity_can_revoke_the_live_family()
    {
        var rig = new Rig();
        var session = await rig.SignInAsync();
        rig.Clock.Advance(TimeSpan.FromSeconds(290));

        await rig.Service.LogoutAsync(session, null, CancellationToken.None);

        rig.Identity.Revoked.Single().ShouldBe(("access-secret-2", "refresh-secret-2"));
    }

    [Fact]
    public async Task Rotating_the_id_keeps_the_tokens_and_kills_the_old_id()
    {
        var rig = new Rig();
        var session = await rig.SignInAsync();

        var rotated = await rig.Service.RotateIdAsync(session, CancellationToken.None);

        rotated.Id.ShouldNotBe(session.Id);
        rotated.AccessToken.ShouldBe(session.AccessToken);
        (await rig.Service.ResolveAsync(session.Id, CancellationToken.None)).IsFailure.ShouldBeTrue();
        (await rig.Service.ResolveAsync(rotated.Id, CancellationToken.None)).Value.RefreshToken.ShouldBe(session.RefreshToken);
    }

    [Fact]
    public async Task With_the_store_down_nothing_is_let_through_and_a_fresh_login_is_revoked_again()
    {
        var rig = new Rig(new DownStore());

        await Should.ThrowAsync<SessionStoreUnavailableException>(() => rig.Service.ResolveAsync(SessionService.NewSessionId(), CancellationToken.None));
        await Should.ThrowAsync<SessionStoreUnavailableException>(() => rig.Service.LoginAsync("a@b.c", "x", null, null, null, CancellationToken.None));
        rig.Identity.Revoked.Single().ShouldBe(("access-secret-1", "refresh-secret-1"));
    }

    [Fact]
    public async Task Roles_come_from_the_access_token_claims()
    {
        var rig = new Rig();
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"role\":[\"operator\",\"customer\"]}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        rig.Identity.LoginReply = LoginOutcome.Granted(new IdentityTokens($"h.{payload}.s", 300, Guid.NewGuid(), "uk", "r", 3600));

        var session = await rig.SignInAsync();

        session.Roles.ShouldBe(["operator", "customer"]);
        session.TenantId.ShouldBe("uk");
    }
}
