using Lab.Auth;
using Lab.SharedKernel;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Lab.Identity.Tests;

public sealed class PasswordResetTests
{
    private const string Password = "a long enough password";
    private const string NewPassword = "a brand new long password";
    private const string Email = "ana@example.com";
    private static readonly AuthSettings Settings = new(new string('k', 48));

    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryEmailSender _outbox = new();
    private readonly InMemoryCustomerStore _customers = new();
    private readonly InMemoryRefreshTokenStore _refreshes;
    private readonly InMemoryPasswordResetTokenStore _resets;
    private readonly InMemoryIssuedAccessTokenStore _issued;
    private readonly InMemoryTokenRevocationStore _revocations;
    private readonly IdentityService _identity;

    public PasswordResetTests()
    {
        _refreshes = new InMemoryRefreshTokenStore(_clock);
        _resets = new InMemoryPasswordResetTokenStore(_clock);
        _issued = new InMemoryIssuedAccessTokenStore(_clock);
        _revocations = new InMemoryTokenRevocationStore(_clock);
        _identity = Build(_customers);
    }

    private IdentityService Build(ICustomerStore customers, PasswordResetSettings? reset = null) =>
        new(customers, new TokenIssuer(Settings, _clock), _clock, null, null, _refreshes, null, null, _outbox, null, null, TestHashers.Fast, _resets, reset, _issued, _revocations);

    private Task<Result> Request(string email = Email) => _identity.RequestPasswordResetAsync(email, CancellationToken.None);

    private Task<Result> Reset(string? token, string? password = NewPassword) => _identity.ResetPasswordAsync(token, password, CancellationToken.None);

    private Task<Result<Session>> Login(string password, string email = Email) => _identity.LoginAsync(email, password, null, CancellationToken.None);

    private string ResetTokenOf(string email = Email) =>
        ConfirmedRegistration.TokenIn(_outbox.To(email).Last(m => m.Kind == EmailKind.PasswordReset));

    private static string TokenIdOf(string accessToken) => new JsonWebToken(accessToken).Id;

    private async Task SignedUp(string email = Email, string? tenant = null) => await _identity.RegisterConfirmedAsync(_outbox, email, Password, tenant);

    [Fact]
    public async Task A_known_account_gets_one_reset_link_with_an_opaque_token_whose_hash_alone_is_stored()
    {
        await SignedUp();

        (await Request("Ana@Example.com")).IsSuccess.ShouldBeTrue();

        var mail = _outbox.To(Email)[^1];
        mail.Kind.ShouldBe(EmailKind.PasswordReset);
        var link = new Uri(ConfirmedRegistration.LinkIn(mail));
        link.Query.ShouldBeEmpty();
        link.Fragment.ShouldStartWith("#/reset-password?token=");
        var token = ResetTokenOf();
        token.ShouldMatch("^[A-Za-z0-9_-]{43}$");
        var stored = _resets.Snapshot().ShouldHaveSingleItem();
        stored.Hash.ShouldBe(ConfirmationTokens.HashOf(token));
        stored.Hash.ShouldNotContain(token);
        stored.ExpiresAt.ShouldBe(_clock.GetUtcNow() + PasswordResetSettings.DefaultLifetime);
    }

    [Fact]
    public async Task Known_unknown_and_pending_addresses_get_the_same_answer_and_only_the_known_one_gets_mail()
    {
        await SignedUp();
        await _identity.RegisterAsync("pending@example.com", Password, CancellationToken.None);
        _outbox.Clear();

        var answers = new[] { await Request(), await Request("nobody@example.com"), await Request("pending@example.com") };

        answers.ShouldAllBe(a => a.IsSuccess);
        _outbox.All.ShouldHaveSingleItem().To.ShouldBe(Email);
        _resets.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Resetting_sets_the_new_password_and_the_old_one_stops_working()
    {
        await SignedUp();
        await Request();

        (await Reset(ResetTokenOf())).IsSuccess.ShouldBeTrue();

        (await Login(Password)).IsFailure.ShouldBeTrue();
        (await Login(NewPassword)).IsSuccess.ShouldBeTrue();
        _outbox.To(Email)[^1].Kind.ShouldBe(EmailKind.PasswordChanged);
    }

    [Fact]
    public async Task A_reset_token_works_once()
    {
        await SignedUp();
        await Request();
        var token = ResetTokenOf();
        await Reset(token);

        var replay = await Reset(token, "yet another long password");

        replay.Error.Code.ShouldBe(IdentityService.InvalidResetCode);
        (await Login(NewPassword)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Sixteen_concurrent_resets_with_one_token_have_exactly_one_winner()
    {
        await SignedUp();
        await Request();
        var token = ResetTokenOf();

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() => Reset(token, $"racing password number {i:00}"))));

        results.Count(r => r.IsSuccess).ShouldBe(1);
    }

    [Fact]
    public async Task The_token_expires_after_the_short_lifetime_and_not_a_second_before()
    {
        await SignedUp();
        await Request();
        var early = ResetTokenOf();
        _clock.Advance(PasswordResetSettings.DefaultLifetime - TimeSpan.FromSeconds(1));
        (await Reset(early)).IsSuccess.ShouldBeTrue();

        await Request();
        var late = ResetTokenOf();
        _clock.Advance(PasswordResetSettings.DefaultLifetime);
        (await Reset(late, "too late for this one")).Error.Code.ShouldBe(IdentityService.InvalidResetCode);
    }

    [Fact]
    public async Task Invalid_expired_used_and_confirmation_tokens_all_get_the_same_answer()
    {
        await SignedUp("used@example.com");
        await Request("used@example.com");
        var used = ResetTokenOf("used@example.com");
        await Reset(used);
        await SignedUp();
        await Request();
        var late = ResetTokenOf();
        await _identity.RegisterAsync("pending@example.com", Password, CancellationToken.None);
        var confirmation = ConfirmedRegistration.TokenIn(_outbox.LastConfirmation("pending@example.com"));
        _clock.Advance(PasswordResetSettings.DefaultLifetime);

        var answers = new[]
        {
            await Reset(used),
            await Reset(late),
            await Reset(confirmation),
            await Reset("not-a-token"),
            await Reset(null),
            await Reset(new string('x', 5000)),
        };

        answers.Select(a => a.Error).Distinct().Count().ShouldBe(1);
        answers[0].Error.Code.ShouldBe(IdentityService.InvalidResetCode);
    }

    [Fact]
    public async Task A_weak_new_password_is_refused_without_spending_the_token()
    {
        await SignedUp();
        await Request();
        var token = ResetTokenOf();

        (await Reset(token, "short")).Error.Code.ShouldBe("identity.weak_password");

        (await Reset(token)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_new_request_kills_the_previous_link()
    {
        await SignedUp();
        await Request();
        var first = ResetTokenOf();
        await Request();
        var second = ResetTokenOf();

        (await Reset(first)).IsFailure.ShouldBeTrue();
        (await Reset(second)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Resetting_revokes_every_refresh_family_and_every_live_access_token_of_the_account()
    {
        await SignedUp();
        await SignedUp("bob@example.com");
        var phone = (await Login(Password)).Value;
        var laptop = (await Login(Password)).Value;
        var rotated = (await _identity.RefreshAsync(laptop.RefreshToken, CancellationToken.None)).Value;
        var bob = (await Login(Password, "bob@example.com")).Value;
        await Request();

        await Reset(ResetTokenOf());

        _refreshes.Snapshot().ShouldAllBe(t => t.CustomerId == bob.CustomerId);
        foreach (var token in new[] { phone.AccessToken, laptop.AccessToken, rotated.AccessToken })
        {
            (await _revocations.IsRevokedAsync(TokenIdOf(token), CancellationToken.None)).ShouldBeTrue();
        }

        (await _revocations.IsRevokedAsync(TokenIdOf(bob.AccessToken), CancellationToken.None)).ShouldBeFalse();
        (await _identity.RefreshAsync(phone.RefreshToken, CancellationToken.None)).IsFailure.ShouldBeTrue();
        (await _identity.RefreshAsync(rotated.RefreshToken, CancellationToken.None)).IsFailure.ShouldBeTrue();
        (await _identity.RefreshAsync(bob.RefreshToken, CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_session_opened_after_the_reset_keeps_working_and_refreshes()
    {
        await SignedUp();
        await Request();
        await Reset(ResetTokenOf());
        _clock.Advance(TimeSpan.FromSeconds(1));

        var session = (await Login(NewPassword)).Value;

        (await _revocations.IsRevokedAsync(TokenIdOf(session.AccessToken), CancellationToken.None)).ShouldBeFalse();
        (await _identity.RefreshAsync(session.RefreshToken, CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_refresh_token_issued_before_the_reset_is_refused_even_if_the_sweep_missed_it()
    {
        await SignedUp();
        var before = (await Login(Password)).Value;
        var stale = _refreshes.Snapshot().Single();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Request();
        await Reset(ResetTokenOf());
        await _refreshes.InsertAsync(stale with { UsedAt = null, ReplacedBy = null }, CancellationToken.None);

        var refreshed = await _identity.RefreshAsync(before.RefreshToken, CancellationToken.None);

        refreshed.Error.Code.ShouldBe("identity.invalid_refresh_token");
        _refreshes.Snapshot().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_write_from_a_copy_read_before_the_reset_cannot_bring_the_old_password_back()
    {
        await SignedUp();
        var stale = (await _customers.FindByEmailAsync(Email, CancellationToken.None))!;
        await Request();
        await Reset(ResetTokenOf());

        await _customers.SaveAsync(stale with { FailedAttempts = 0 }, CancellationToken.None);

        (await Login(Password)).IsFailure.ShouldBeTrue();
        (await Login(NewPassword)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task The_reset_writes_only_the_password_fields_so_a_second_factor_enabled_meanwhile_survives()
    {
        await SignedUp();
        var readByTheReset = (await _customers.FindByEmailAsync(Email, CancellationToken.None))!;
        await _customers.SaveAsync(readByTheReset with { TotpSecret = "enabled meanwhile", TotpEnabled = true }, CancellationToken.None);

        var changed = await _customers.ChangePasswordAsync(readByTheReset with { PasswordHash = "new hash", PasswordChangedAt = _clock.GetUtcNow() }, readByTheReset.PasswordChangedAt, CancellationToken.None);

        changed.ShouldBeTrue();
        var stored = (await _customers.GetAsync(readByTheReset.Id, CancellationToken.None))!;
        stored.PasswordHash.ShouldBe("new hash");
        stored.PasswordChangedAt.ShouldBe(_clock.GetUtcNow());
        stored.TotpEnabled.ShouldBeTrue();
        stored.TotpSecret.ShouldBe("enabled meanwhile");
    }

    [Fact]
    public async Task Resetting_lifts_a_lockout_but_keeps_the_second_factor()
    {
        await SignedUp();
        var id = (await _customers.FindByEmailAsync(Email, CancellationToken.None))!.Id;
        await _identity.EnrollTotpAsync(id, CancellationToken.None);
        var secret = (await _customers.GetAsync(id, CancellationToken.None))!.TotpSecret!;
        (await _identity.ConfirmTotpAsync(id, Totp.Code(secret, Totp.StepOf(_clock.GetUtcNow())), CancellationToken.None)).IsSuccess.ShouldBeTrue();
        for (var i = 0; i < IdentityService.MaxFailedAttempts; i++)
        {
            await Login("wrong password attempt");
        }

        await Request();
        await Reset(ResetTokenOf());

        var customer = (await _customers.GetAsync(id, CancellationToken.None))!;
        customer.LockedUntil.ShouldBeNull();
        customer.TotpEnabled.ShouldBeTrue();
        (await Login(NewPassword)).Error.Code.ShouldBe("identity.totp_required");
    }

    [Fact]
    public async Task Requests_are_capped_per_address_and_the_cap_is_the_same_for_a_stranger()
    {
        await SignedUp();
        var max = PasswordResetSettings.Default.MaxRequestsPerWindow;
        for (var i = 0; i < max; i++)
        {
            (await Request()).IsSuccess.ShouldBeTrue();
            (await Request("stranger@example.com")).IsSuccess.ShouldBeTrue();
        }

        var known = await Request();
        var stranger = await Request("stranger@example.com");

        known.Error.ShouldBe(stranger.Error);
        known.Error.Code.ShouldBe(IdentityService.ResetRateLimitedCode);
        _identity.PasswordResetRetryAfterSeconds(Email).ShouldBe(3600);
        _outbox.To(Email).Count(m => m.Kind == EmailKind.PasswordReset).ShouldBe(max);
        _clock.Advance(TimeSpan.FromHours(1));
        (await Request()).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task The_reset_mails_follow_the_bank_language_and_carry_no_long_dash()
    {
        await SignedUp("bia@example.com", "br");
        await SignedUp("cris@example.com", "uk");
        await Request("bia@example.com");
        await Request("cris@example.com");
        await Reset(ResetTokenOf("bia@example.com"));

        _outbox.To("bia@example.com").Where(m => m.Kind == EmailKind.PasswordReset).Single().Subject.ShouldBe("Redefina sua senha");
        _outbox.To("bia@example.com")[^1].Subject.ShouldBe("Sua senha foi alterada");
        _outbox.To("cris@example.com")[^1].Subject.ShouldBe("Reset your password");
        foreach (var mail in _outbox.All.Where(m => m.Kind is EmailKind.PasswordReset or EmailKind.PasswordChanged))
        {
            (mail.Subject + mail.Body).ShouldNotContain("\u2014");
            (mail.Subject + mail.Body).Where(c => c > 0x7f && c is not ('ç' or 'ã' or 'é' or 'ê' or 'á' or 'õ' or 'ó' or 'í' or 'ú' or 'â')).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task A_failing_mail_provider_never_changes_the_answer_of_the_request()
    {
        var identity = new IdentityService(_customers, new TokenIssuer(Settings, _clock), _clock, emailSender: new ThrowingSender(), passwords: TestHashers.Fast);
        var id = (await identity.RegisterAsync(Email, Password, CancellationToken.None)).Value;
        await _customers.SaveAsync((await _customers.GetAsync(id, CancellationToken.None))! with { Pending = false }, CancellationToken.None);

        (await identity.RequestPasswordResetAsync(Email, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        (await identity.RequestPasswordResetAsync("nobody@example.com", CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_login_with_the_old_password_that_races_the_reset_is_undone_and_answers_like_a_wrong_password()
    {
        var racing = new ResetDuringCall(_customers, _clock);
        var identity = Build(racing);
        await identity.RegisterConfirmedAsync(_outbox, Email, Password);
        racing.ArmOnSave();

        var login = await identity.LoginAsync(Email, Password, null, CancellationToken.None);

        racing.Fired.ShouldBeTrue();
        login.Error.Code.ShouldBe("identity.invalid_credentials");
        _refreshes.Snapshot().ShouldBeEmpty();
        _issued.Count.ShouldBe(1);
        var live = (await _issued.LiveForAsync(racing.CustomerId, _clock.GetUtcNow(), CancellationToken.None)).ShouldHaveSingleItem();
        (await _revocations.IsRevokedAsync(live.TokenId, CancellationToken.None)).ShouldBeTrue();
    }

    [Fact]
    public async Task A_refresh_that_races_the_reset_is_undone_even_though_it_had_already_rotated()
    {
        var racing = new ResetDuringCall(_customers, _clock);
        var identity = Build(racing);
        await identity.RegisterConfirmedAsync(_outbox, Email, Password);
        var session = (await identity.LoginAsync(Email, Password, null, CancellationToken.None)).Value;
        racing.ArmOnGet();

        var refreshed = await identity.RefreshAsync(session.RefreshToken, CancellationToken.None);

        racing.Fired.ShouldBeTrue();
        refreshed.Error.Code.ShouldBe("identity.invalid_refresh_token");
        _refreshes.Snapshot().ShouldBeEmpty();
        var newest = (await _issued.LiveForAsync(racing.CustomerId, _clock.GetUtcNow(), CancellationToken.None)).Where(t => t.TokenId != TokenIdOf(session.AccessToken)).ShouldHaveSingleItem();
        (await _revocations.IsRevokedAsync(newest.TokenId, CancellationToken.None)).ShouldBeTrue();
    }

    private sealed class ResetDuringCall(InMemoryCustomerStore inner, TimeProvider clock) : ICustomerStore
    {
        private int _armedSave;
        private int _armedGet;

        public bool Fired { get; private set; }

        public Guid CustomerId { get; private set; }

        public void ArmOnSave() => _armedSave = 1;

        public void ArmOnGet() => _armedGet = 1;

        public Task<bool> TryInsertAsync(Customer customer, CancellationToken ct) => inner.TryInsertAsync(customer, ct);

        public Task<Customer?> FindByEmailAsync(string email, CancellationToken ct) => inner.FindByEmailAsync(email, ct);

        public async Task<Customer?> GetAsync(Guid id, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _armedGet, 0) == 1)
            {
                await ChangeAsync(id, ct);
            }

            return await inner.GetAsync(id, ct);
        }

        public async Task SaveAsync(Customer customer, CancellationToken ct)
        {
            await inner.SaveAsync(customer, ct);
            if (Interlocked.Exchange(ref _armedSave, 0) == 1)
            {
                await ChangeAsync(customer.Id, ct);
            }
        }

        public Task<bool> ChangePasswordAsync(Customer customer, DateTimeOffset? expectedPasswordChangedAt, CancellationToken ct) => inner.ChangePasswordAsync(customer, expectedPasswordChangedAt, ct);

        public Task<int> DeletePendingOlderThanAsync(DateTimeOffset cutoff, DateTimeOffset now, CancellationToken ct) => inner.DeletePendingOlderThanAsync(cutoff, now, ct);

        private async Task ChangeAsync(Guid id, CancellationToken ct)
        {
            var current = (await inner.GetAsync(id, ct))!;
            CustomerId = id;
            Fired = await inner.ChangePasswordAsync(current with { PasswordHash = "changed elsewhere", PasswordChangedAt = clock.GetUtcNow() }, current.PasswordChangedAt, ct);
        }
    }

    private sealed class ThrowingSender : IEmailSender
    {
        public Task SendAsync(OutgoingEmail email, CancellationToken ct) => throw new InvalidOperationException("smtp down");
    }
}

public sealed class PendingAccountCleanupTests
{
    private const string Password = "a long enough password";
    private static readonly AuthSettings Settings = new(new string('k', 48));
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);

    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryEmailSender _outbox = new();
    private readonly InMemoryCustomerStore _customers = new();
    private readonly IdentityService _identity;

    public PendingAccountCleanupTests()
    {
        _identity = new IdentityService(_customers, new TokenIssuer(Settings, _clock), _clock, emailSender: _outbox, passwords: TestHashers.Fast);
    }

    private Task<int> Sweep() => _identity.PurgePendingAccountsAsync(Week, CancellationToken.None);

    [Fact]
    public async Task A_pending_account_older_than_the_limit_is_deleted_and_its_e_mail_is_free_again()
    {
        var first = (await _identity.RegisterAsync("late@example.com", Password, CancellationToken.None)).Value;
        _clock.Advance(Week + TimeSpan.FromSeconds(1));

        (await Sweep()).ShouldBe(1);

        (await _customers.GetAsync(first, CancellationToken.None)).ShouldBeNull();
        (await _customers.FindByEmailAsync("late@example.com", CancellationToken.None)).ShouldBeNull();
        var second = await _identity.RegisterAsync("late@example.com", Password, CancellationToken.None);
        second.IsSuccess.ShouldBeTrue();
        second.Value.ShouldNotBe(first);
        (await _identity.ConfirmEmailAsync(ConfirmedRegistration.TokenIn(_outbox.LastConfirmation("late@example.com")), CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Young_pending_accounts_and_confirmed_accounts_of_any_age_stay()
    {
        await _identity.RegisterConfirmedAsync(_outbox, "old@example.com", Password);
        _clock.Advance(Week);
        await _identity.RegisterAsync("young@example.com", Password, CancellationToken.None);

        (await Sweep()).ShouldBe(0);

        (await _customers.FindByEmailAsync("old@example.com", CancellationToken.None)).ShouldNotBeNull();
        (await _customers.FindByEmailAsync("young@example.com", CancellationToken.None)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Signing_up_again_or_asking_for_a_new_link_restarts_the_age()
    {
        await _identity.RegisterAsync("again@example.com", Password, CancellationToken.None);
        await _identity.RegisterAsync("resend@example.com", Password, CancellationToken.None);
        _clock.Advance(Week - TimeSpan.FromHours(1));
        await _identity.RegisterAsync("again@example.com", Password, CancellationToken.None);
        await _identity.ResendConfirmationAsync("resend@example.com", CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(2));

        (await Sweep()).ShouldBe(0);

        _clock.Advance(Week);
        (await Sweep()).ShouldBe(2);
    }

    [Fact]
    public async Task A_pending_account_from_before_the_field_existed_ages_from_the_first_sweep()
    {
        var legacy = new Customer(Guid.CreateVersion7(), "legacy@example.com", "hash", null, false, 0, 0, null, Pending: true);
        await _customers.TryInsertAsync(legacy, CancellationToken.None);

        (await Sweep()).ShouldBe(0);
        (await _customers.GetAsync(legacy.Id, CancellationToken.None))!.PendingSince.ShouldBe(_clock.GetUtcNow());

        _clock.Advance(Week + TimeSpan.FromSeconds(1));
        (await Sweep()).ShouldBe(1);
    }

    [Fact]
    public async Task A_renewal_read_before_the_confirmation_cannot_make_the_account_pending_again()
    {
        await _identity.RegisterAsync("race@example.com", Password, CancellationToken.None);
        var readByTheResend = (await _customers.FindByEmailAsync("race@example.com", CancellationToken.None))!;
        (await _identity.ConfirmEmailAsync(ConfirmedRegistration.TokenIn(_outbox.LastConfirmation("race@example.com")), CancellationToken.None)).IsSuccess.ShouldBeTrue();

        await _customers.SaveAsync(readByTheResend with { PendingSince = _clock.GetUtcNow() }, CancellationToken.None);

        (await _customers.FindByEmailAsync("race@example.com", CancellationToken.None))!.Pending.ShouldBeFalse();
        _clock.Advance(Week + Week);
        (await Sweep()).ShouldBe(0);
        (await _identity.LoginAsync("race@example.com", Password, null, CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_confirmation_that_lands_after_the_delete_finds_nothing_and_resurrects_nothing()
    {
        await _identity.RegisterAsync("gone@example.com", Password, CancellationToken.None);
        var stale = (await _customers.FindByEmailAsync("gone@example.com", CancellationToken.None))!;
        _clock.Advance(Week + TimeSpan.FromSeconds(1));
        await Sweep();

        await _customers.SaveAsync(stale with { Pending = false }, CancellationToken.None);

        (await _customers.GetAsync(stale.Id, CancellationToken.None)).ShouldBeNull();
        (await _identity.LoginAsync("gone@example.com", Password, null, CancellationToken.None)).IsFailure.ShouldBeTrue();
    }
}
