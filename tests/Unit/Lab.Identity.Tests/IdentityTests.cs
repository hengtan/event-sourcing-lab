using Lab.Auth;
using Lab.SharedKernel;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Lab.Identity.Tests;

public sealed class FixedClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public sealed class PasswordAndTotpTests
{
    [Fact]
    public void A_password_verifies_only_against_its_own_hash_and_each_hash_has_its_own_salt()
    {
        var first = Passwords.Hash("correct horse battery");
        var second = Passwords.Hash("correct horse battery");

        Passwords.Verify("correct horse battery", first).ShouldBeTrue();
        Passwords.Verify("correct horse batterz", first).ShouldBeFalse();
        first.ShouldNotBe(second);
        first.ShouldStartWith("pbkdf2-sha256$600000$");
        first.ShouldNotContain("correct");
    }

    [Fact]
    public void A_malformed_stored_hash_never_verifies()
    {
        Passwords.Verify("x", "plain-text").ShouldBeFalse();
        Passwords.Verify("x", "md5$1$a$b").ShouldBeFalse();
    }

    [Theory]
    [InlineData(1L, "287082")]
    [InlineData(37037036L, "081804")]
    public void The_codes_match_the_rfc_6238_reference_vectors(long step, string expected) =>
        Totp.Code("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", step).ShouldBe(expected);

    [Fact]
    public void A_code_is_accepted_one_step_either_side_and_never_twice()
    {
        var secret = Totp.NewSecret();
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 10, TimeSpan.Zero);
        var step = Totp.StepOf(now);

        Totp.Verify(secret, Totp.Code(secret, step), now, 0).ShouldBe(step);
        Totp.Verify(secret, Totp.Code(secret, step - 1), now, 0).ShouldBe(step - 1);
        Totp.Verify(secret, Totp.Code(secret, step + 1), now, 0).ShouldBe(step + 1);
        Totp.Verify(secret, Totp.Code(secret, step + 5), now, 0).ShouldBeNull();
        Totp.Verify(secret, Totp.Code(secret, step), now, step).ShouldBeNull();
    }
}

public sealed class IdentityServiceTests
{
    private const string Password = "a long enough password";
    private static readonly AuthSettings Settings = new(new string('k', 48));

    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryEmailSender _outbox = new();
    private readonly IdentityService _identity;

    public IdentityServiceTests() =>
        _identity = new IdentityService(new InMemoryCustomerStore(), new TokenIssuer(Settings, _clock), _clock, emailSender: _outbox);

    private Task<Guid> RegisterAsync(string email = "ana@example.com") =>
        _identity.RegisterConfirmedAsync(_outbox, email, Password);

    [Fact]
    public async Task Registering_normalizes_the_email_and_refuses_a_second_account_with_it()
    {
        await RegisterAsync("Ana@Example.com");
        var again = await _identity.RegisterAsync("  ana@example.COM ", Password, CancellationToken.None);

        again.Error.Code.ShouldBe("identity.email_taken");
        again.Error.Type.ShouldBe(ErrorType.Conflict);
    }

    [Theory]
    [InlineData("", "a long enough password", "identity.invalid_email")]
    [InlineData("no-at-sign", "a long enough password", "identity.invalid_email")]
    [InlineData("ana@example.com", "short", "identity.weak_password")]
    public async Task Bad_input_is_refused_with_a_stable_code(string email, string password, string code) =>
        (await _identity.RegisterAsync(email, password, CancellationToken.None)).Error.Code.ShouldBe(code);

    [Fact]
    public async Task A_login_returns_a_signed_token_that_names_the_customer_and_expires_in_five_minutes()
    {
        var id = await RegisterAsync();
        var session = (await _identity.LoginAsync("ana@example.com", Password, null, CancellationToken.None)).Value;

        var validation = await new JsonWebTokenHandler().ValidateTokenAsync(session.AccessToken, new TokenValidationParameters
        {
            ValidIssuer = Settings.Issuer,
            ValidAudience = Settings.Audience,
            IssuerSigningKey = Settings.Key,
            ValidateLifetime = false,
        });

        validation.IsValid.ShouldBeTrue();
        validation.Claims[LabClaims.Subject].ShouldBe(id.ToString());
        validation.Claims[LabClaims.Role].ShouldBe(LabRoles.Customer);
        session.ExpiresInSeconds.ShouldBe(300);
        session.CustomerId.ShouldBe(id);
    }

    [Fact]
    public async Task An_unknown_email_and_a_wrong_password_look_exactly_the_same()
    {
        await RegisterAsync();

        var unknown = await _identity.LoginAsync("nobody@example.com", Password, null, CancellationToken.None);
        var wrong = await _identity.LoginAsync("ana@example.com", "wrong password here", null, CancellationToken.None);

        unknown.Error.ShouldBe(wrong.Error);
        unknown.Error.Type.ShouldBe(ErrorType.Unauthorized);
    }

    [Fact]
    public async Task Five_wrong_passwords_lock_the_account_even_for_the_right_one_until_the_lock_expires()
    {
        await RegisterAsync();
        for (var i = 0; i < IdentityService.MaxFailedAttempts; i++)
        {
            await _identity.LoginAsync("ana@example.com", "wrong password here", null, CancellationToken.None);
        }

        var locked = await _identity.LoginAsync("ana@example.com", Password, null, CancellationToken.None);
        locked.Error.Code.ShouldBe("identity.locked");
        locked.Error.Type.ShouldBe(ErrorType.TooManyRequests);

        _clock.Advance(IdentityService.LockFor + TimeSpan.FromSeconds(1));
        (await _identity.LoginAsync("ana@example.com", Password, null, CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_success_clears_the_failed_attempts()
    {
        await RegisterAsync();
        for (var i = 0; i < IdentityService.MaxFailedAttempts - 1; i++)
        {
            await _identity.LoginAsync("ana@example.com", "wrong password here", null, CancellationToken.None);
        }

        (await _identity.LoginAsync("ana@example.com", Password, null, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        await _identity.LoginAsync("ana@example.com", "wrong password here", null, CancellationToken.None);
        (await _identity.LoginAsync("ana@example.com", Password, null, CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Two_factor_is_required_once_confirmed_and_a_code_cannot_be_used_twice()
    {
        var id = await RegisterAsync();
        var enrollment = (await _identity.EnrollTotpAsync(id, CancellationToken.None)).Value;
        var first = Totp.Code(enrollment.Secret, Totp.StepOf(_clock.GetUtcNow()));

        (await _identity.LoginAsync("ana@example.com", Password, null, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        (await _identity.ConfirmTotpAsync(id, first, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        var missing = await _identity.LoginAsync("ana@example.com", Password, null, CancellationToken.None);
        missing.Error.Code.ShouldBe("identity.totp_required");

        _clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        var next = Totp.Code(enrollment.Secret, Totp.StepOf(_clock.GetUtcNow()));
        (await _identity.LoginAsync("ana@example.com", Password, next, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        (await _identity.LoginAsync("ana@example.com", Password, next, CancellationToken.None)).Error.Code.ShouldBe("identity.invalid_credentials");
        (await _identity.LoginAsync("ana@example.com", Password, first, CancellationToken.None)).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task A_wrong_code_does_not_confirm_two_factor()
    {
        var id = await RegisterAsync();
        await _identity.EnrollTotpAsync(id, CancellationToken.None);

        (await _identity.ConfirmTotpAsync(id, "000000", CancellationToken.None)).Error.Code.ShouldBe("identity.totp_invalid");
        (await _identity.GetAsync(id, CancellationToken.None)).Value.TotpEnabled.ShouldBeFalse();
    }
}
