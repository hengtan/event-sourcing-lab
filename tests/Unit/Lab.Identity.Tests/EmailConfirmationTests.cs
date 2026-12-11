using Lab.Auth;
using Lab.SharedKernel;

namespace Lab.Identity.Tests;

public sealed class EmailConfirmationTests
{
    private const string Password = "a long enough password";
    private const string Email = "ana@example.com";
    private static readonly AuthSettings Settings = new(new string('k', 48));

    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryEmailSender _outbox = new();
    private readonly InMemoryConfirmationTokenStore _tokens;
    private readonly IdentityService _identity;

    public EmailConfirmationTests()
    {
        _tokens = new InMemoryConfirmationTokenStore(_clock);
        _identity = Build(_outbox);
    }

    private IdentityService Build(IEmailSender sender, EmailFlowSettings? flow = null) =>
        new(new InMemoryCustomerStore(), new TokenIssuer(Settings, _clock), _clock, emailSender: sender, confirmationTokens: _tokens, emailFlow: flow);

    private Task<Result<Guid>> Register(string email = Email, string password = Password, string? tenant = null) =>
        _identity.RegisterAsync(email, password, tenant, CancellationToken.None);

    private Task<Result> Confirm(string? token) => _identity.ConfirmEmailAsync(token, CancellationToken.None);

    private Task<Result<Session>> Login(string email = Email, string password = Password) =>
        _identity.LoginAsync(email, password, null, CancellationToken.None);

    private string TokenOf(string email = Email) => ConfirmedRegistration.TokenIn(_outbox.LastConfirmation(email));

    [Fact]
    public async Task Registering_stores_a_pending_account_and_mails_one_confirmation_link()
    {
        (await Register("Ana@Example.com")).IsSuccess.ShouldBeTrue();

        var mail = _outbox.To(Email).ShouldHaveSingleItem();
        mail.Kind.ShouldBe(EmailKind.Confirmation);
        mail.Body.ShouldContain("http://localhost:5173/#/confirm-email?token=");
        var link = new Uri(ConfirmedRegistration.LinkIn(mail));
        link.Query.ShouldBeEmpty();
        link.Fragment.ShouldStartWith("#/confirm-email?token=");
        (await Login()).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task The_token_is_opaque_256_bits_and_only_its_hash_is_stored()
    {
        await Register();
        var token = TokenOf();

        token.Length.ShouldBe(43);
        token.ShouldMatch("^[A-Za-z0-9_-]{43}$");
        var stored = _tokens.Snapshot().ShouldHaveSingleItem();
        stored.Hash.ShouldBe(ConfirmationTokens.HashOf(token));
        stored.Hash.ShouldNotContain(token);
        stored.ExpiresAt.ShouldBe(_clock.GetUtcNow().AddHours(24));
    }

    [Fact]
    public async Task Two_registrations_never_share_a_token()
    {
        await Register("a@example.com");
        await Register("b@example.com");

        TokenOf("a@example.com").ShouldNotBe(TokenOf("b@example.com"));
    }

    [Fact]
    public async Task Confirming_activates_the_account_and_the_login_then_works()
    {
        await Register();

        (await Confirm(TokenOf())).IsSuccess.ShouldBeTrue();

        (await Login()).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_token_works_once_and_the_replay_is_refused()
    {
        await Register();
        var token = TokenOf();
        await Confirm(token);

        var replay = await Confirm(token);

        replay.Error.Code.ShouldBe(IdentityService.InvalidConfirmationCode);
        replay.Error.Type.ShouldBe(ErrorType.Validation);
    }

    [Fact]
    public async Task Invalid_expired_and_used_tokens_get_exactly_the_same_answer()
    {
        await Register("used@example.com");
        var used = TokenOf("used@example.com");
        await Confirm(used);
        await Register("late@example.com");
        var late = TokenOf("late@example.com");
        _clock.Advance(TimeSpan.FromHours(24));

        var answers = new[]
        {
            await Confirm(used),
            await Confirm(late),
            await Confirm("not-a-token"),
            await Confirm(string.Empty),
            await Confirm(null),
            await Confirm(new string('x', 5000)),
        };

        answers.Select(a => a.Error).Distinct().Count().ShouldBe(1);
        answers[0].Error.Code.ShouldBe(IdentityService.InvalidConfirmationCode);
    }

    [Fact]
    public async Task A_token_is_good_until_the_expiry_and_not_a_second_after()
    {
        await Register();
        var token = TokenOf();
        _clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1));

        (await Confirm(token)).IsSuccess.ShouldBeTrue();

        await Register("late@example.com");
        var late = TokenOf("late@example.com");
        _clock.Advance(TimeSpan.FromHours(24));
        (await Confirm(late)).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task The_expiry_follows_configuration()
    {
        var identity = Build(_outbox, EmailFlowSettings.Default with { ConfirmationLifetime = TimeSpan.FromHours(2) });
        await identity.RegisterAsync(Email, Password, null, CancellationToken.None);
        var token = TokenOf();
        _clock.Advance(TimeSpan.FromHours(2));

        (await identity.ConfirmEmailAsync(token, CancellationToken.None)).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task Sixteen_concurrent_confirmations_with_one_token_have_exactly_one_winner()
    {
        await Register();
        var token = TokenOf();

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => Confirm(token))));

        results.Count(r => r.IsSuccess).ShouldBe(1);
    }

    [Fact]
    public async Task An_unconfirmed_account_is_refused_with_the_error_of_an_unknown_one_even_with_the_right_password()
    {
        await Register();

        var pending = await Login();
        var unknown = await Login("ghost@example.com");
        var wrongPassword = await Login(password: "wrong password here");

        pending.Error.ShouldBe(unknown.Error);
        wrongPassword.Error.ShouldBe(unknown.Error);
        pending.Error.Code.ShouldBe("identity.invalid_credentials");
    }

    [Fact]
    public async Task An_unconfirmed_account_locks_after_five_failures_like_an_unknown_e_mail()
    {
        await Register();

        Error pending = default!;
        Error unknown = default!;
        for (var i = 0; i < IdentityService.MaxFailedAttempts + 1; i++)
        {
            pending = (await Login()).Error;
            unknown = (await Login("ghost@example.com")).Error;
            pending.ShouldBe(unknown);
        }

        pending.Code.ShouldBe("identity.locked");
    }

    [Fact]
    public async Task Registering_an_e_mail_that_has_an_account_mails_a_notice_and_changes_nothing()
    {
        await Register();
        await Confirm(TokenOf());
        _outbox.Clear();

        var again = await Register(password: "an entirely different password");

        again.Error.Code.ShouldBe(IdentityService.EmailTakenCode);
        var mail = _outbox.To(Email).ShouldHaveSingleItem();
        mail.Kind.ShouldBe(EmailKind.AlreadyRegistered);
        mail.Body.ShouldNotContain("token");
        (await Login()).IsSuccess.ShouldBeTrue();
        (await Login(password: "an entirely different password")).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task Registering_again_before_confirming_replaces_the_password_and_kills_the_older_link()
    {
        await Register();
        var first = TokenOf();

        await Register(password: "the password of the second attempt");
        var second = TokenOf();

        second.ShouldNotBe(first);
        (await Confirm(first)).IsFailure.ShouldBeTrue();
        (await Confirm(second)).IsSuccess.ShouldBeTrue();
        (await Login(password: "the password of the second attempt")).IsSuccess.ShouldBeTrue();
        (await Login()).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task Mail_goes_out_in_the_language_of_the_bank()
    {
        await Register("bia@example.com", tenant: "br");
        await Register("cris@example.com", tenant: "uk");

        _outbox.To("bia@example.com").Single().Subject.ShouldBe("Confirme seu e-mail");
        _outbox.To("cris@example.com").Single().Subject.ShouldBe("Confirm your e-mail");
    }

    [Fact]
    public async Task No_mail_text_carries_a_long_dash_or_an_emoji()
    {
        await Register("bia@example.com", tenant: "br");
        await Register("cris@example.com", tenant: "uk");
        await Confirm(TokenOf("bia@example.com"));
        await Register("bia@example.com", tenant: "br");
        await Confirm(TokenOf("cris@example.com"));
        await Register("cris@example.com", tenant: "uk");

        _outbox.All.Count.ShouldBe(4);
        foreach (var mail in _outbox.All)
        {
            (mail.Subject + mail.Body).ShouldNotContain("\u2014");
            (mail.Subject + mail.Body).Where(c => c > 0x7f && c is not ('ç' or 'ã' or 'é' or 'ê' or 'á' or 'õ' or 'ó' or 'í' or 'ú' or 'â')).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task Resending_for_a_pending_account_sends_a_new_link_and_invalidates_the_old_one()
    {
        await Register();
        var first = TokenOf();

        (await _identity.ResendConfirmationAsync(Email, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        var second = TokenOf();

        second.ShouldNotBe(first);
        (await Confirm(first)).IsFailure.ShouldBeTrue();
        (await Confirm(second)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Resending_answers_the_same_for_a_pending_a_confirmed_and_an_unknown_address()
    {
        await Register("pending@example.com");
        await Register("done@example.com");
        await Confirm(TokenOf("done@example.com"));
        _outbox.Clear();

        var pending = await _identity.ResendConfirmationAsync("pending@example.com", CancellationToken.None);
        var confirmed = await _identity.ResendConfirmationAsync("done@example.com", CancellationToken.None);
        var unknown = await _identity.ResendConfirmationAsync("ghost@example.com", CancellationToken.None);

        new[] { pending, confirmed, unknown }.ShouldAllBe(r => r.IsSuccess);
        _outbox.To("pending@example.com").Single().Kind.ShouldBe(EmailKind.Confirmation);
        _outbox.To("done@example.com").Single().Kind.ShouldBe(EmailKind.AlreadyRegistered);
        _outbox.To("ghost@example.com").ShouldBeEmpty();
    }

    [Fact]
    public async Task Resending_is_capped_per_address_and_the_cap_is_the_same_for_a_stranger()
    {
        await Register();
        var limit = EmailFlowSettings.Default.MaxSendsPerWindow;

        Result? real = null;
        Result? stranger = null;
        for (var i = 0; i < limit + 1; i++)
        {
            real = await _identity.ResendConfirmationAsync(Email, CancellationToken.None);
            stranger = await _identity.ResendConfirmationAsync("ghost@example.com", CancellationToken.None);
        }

        real!.Error.ShouldBe(stranger!.Error);
        real.Error.Code.ShouldBe(IdentityService.ConfirmationRateLimitedCode);
        real.Error.Type.ShouldBe(ErrorType.TooManyRequests);
        _outbox.To(Email).Count.ShouldBe(limit);
        _identity.ResendRetryAfterSeconds(Email).ShouldBeInRange(1, 3600);
    }

    [Fact]
    public async Task The_resend_budget_comes_back_when_the_window_ends()
    {
        await Register();
        for (var i = 0; i < EmailFlowSettings.Default.MaxSendsPerWindow; i++)
        {
            await _identity.ResendConfirmationAsync(Email, CancellationToken.None);
        }

        (await _identity.ResendConfirmationAsync(Email, CancellationToken.None)).IsFailure.ShouldBeTrue();
        _clock.Advance(TimeSpan.FromHours(1));

        (await _identity.ResendConfirmationAsync(Email, CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Hammering_the_sign_up_cannot_mail_bomb_an_address_and_still_answers_the_same()
    {
        var results = new List<Result<Guid>>();
        for (var i = 0; i < 20; i++)
        {
            results.Add(await Register(password: $"password number {i} for the sign up"));
        }

        _outbox.To(Email).Count.ShouldBe(EmailFlowSettings.Default.MaxSendsPerWindow);
        results.Skip(1).Select(r => r.Error).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task A_failing_mail_provider_never_changes_the_answer_of_the_sign_up()
    {
        var identity = Build(new ThrowingSender());

        var created = await identity.RegisterAsync(Email, Password, null, CancellationToken.None);
        var again = await identity.RegisterAsync(Email, Password, null, CancellationToken.None);

        created.IsSuccess.ShouldBeTrue();
        again.Error.Code.ShouldBe(IdentityService.EmailTakenCode);
    }

    [Fact]
    public async Task An_account_that_was_never_confirmed_keeps_its_pending_state_after_the_token_expires()
    {
        await Register();
        var token = TokenOf();
        _clock.Advance(TimeSpan.FromHours(25));

        (await Confirm(token)).IsFailure.ShouldBeTrue();
        (await Login()).IsFailure.ShouldBeTrue();
        (await _identity.ResendConfirmationAsync(Email, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        (await Confirm(TokenOf())).IsSuccess.ShouldBeTrue();
        (await Login()).IsSuccess.ShouldBeTrue();
    }

    private sealed class ThrowingSender : IEmailSender
    {
        public Task SendAsync(OutgoingEmail email, CancellationToken ct) => throw new InvalidOperationException("smtp down");
    }
}

public sealed class SendBudgetTests
{
    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public void An_address_gets_its_allowance_then_is_refused_until_the_window_ends()
    {
        var budget = new SendBudget(_clock, 2, TimeSpan.FromMinutes(10));

        budget.TryTake("a@example.com").ShouldBeTrue();
        budget.TryTake("a@example.com").ShouldBeTrue();
        budget.TryTake("a@example.com").ShouldBeFalse();
        budget.TryTake("b@example.com").ShouldBeTrue();
        budget.RetryAfterSeconds("a@example.com").ShouldBe(600);
        _clock.Advance(TimeSpan.FromMinutes(10));
        budget.TryTake("a@example.com").ShouldBeTrue();
    }

    [Fact]
    public void Memory_is_bounded_and_never_locks_a_new_address_out_when_full()
    {
        var budget = new SendBudget(_clock, 1, TimeSpan.FromMinutes(10), capacity: 3);
        for (var i = 0; i < 10; i++)
        {
            budget.TryTake($"user{i}@example.com").ShouldBeTrue();
        }

        budget.Count.ShouldBeLessThanOrEqualTo(3);
    }
}
