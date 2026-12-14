using Lab.Auth;
using Lab.SharedKernel;

namespace Lab.Identity.Tests;

public sealed class EmailValidationTests
{
    [Theory]
    [InlineData("ana@example.com", "ana@example.com")]
    [InlineData("  Ana.Silva+promo@Example.COM  ", "ana.silva+promo@example.com")]
    [InlineData("a_b-c@sub.domain.co.uk", "a_b-c@sub.domain.co.uk")]
    [InlineData("x@a-b.io", "x@a-b.io")]
    [InlineData("user123@xn--80ak6aa92e.com", "user123@xn--80ak6aa92e.com")]
    [InlineData("ana@example.com\n", "ana@example.com")]
    public void A_reasonable_address_is_trimmed_and_lowercased(string raw, string expected)
    {
        EmailAddress.TryNormalize(raw, out var normalized).ShouldBeTrue();
        normalized.ShouldBe(expected);
    }

    [Theory]
    [InlineData("<img/src=x/onerror=alert(1)>@example.com")]
    [InlineData("<script>alert(1)</script>@example.com")]
    [InlineData("ana@exa<mple.com")]
    [InlineData("ana@example.com>")]
    [InlineData("\"ana\"@example.com")]
    [InlineData("o'brien@example.com")]
    [InlineData("an`a@example.com")]
    [InlineData("ana silva@example.com")]
    [InlineData("ana@exa mple.com")]
    [InlineData("ana@exam\nple.com")]
    [InlineData("ana\r\n@example.com")]
    [InlineData("ana\t@example.com")]
    [InlineData("ana\0@example.com")]
    [InlineData("ana\u0007@example.com")]
    [InlineData("ana@example.com\u0000")]
    [InlineData("ana@@example.com")]
    [InlineData("ana@exam@ple.com")]
    [InlineData("@example.com")]
    [InlineData("ana@")]
    [InlineData("ana")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".ana@example.com")]
    [InlineData("ana.@example.com")]
    [InlineData("a..na@example.com")]
    [InlineData("ana@.example.com")]
    [InlineData("ana@example..com")]
    [InlineData("ana@example.com.")]
    [InlineData("ana@-example.com")]
    [InlineData("ana@example-.com")]
    [InlineData("ana@localhost")]
    [InlineData("ana@example.c")]
    [InlineData("ana@example.123")]
    [InlineData("ana@[127.0.0.1]")]
    [InlineData("ana@127.0.0.1")]
    [InlineData("ana(comment)@example.com")]
    [InlineData("ana,bob@example.com")]
    [InlineData("ana;bob@example.com")]
    [InlineData("ana=x@example.com")]
    [InlineData("ana%40evil.com@example.com")]
    [InlineData("ana'--@example.com")]
    [InlineData("ana\\@example.com")]
    [InlineData("josé@example.com")]
    [InlineData("ana@exaçmple.com")]
    [InlineData("ana@example.com‮")]
    [InlineData("ana@exam_ple.com")]
    public void A_malicious_or_malformed_address_is_refused(string raw) =>
        EmailAddress.TryNormalize(raw, out _).ShouldBeFalse();

    [Fact]
    public void Null_is_refused()
    {
        EmailAddress.TryNormalize(null, out var normalized).ShouldBeFalse();
        normalized.ShouldBeEmpty();
    }

    [Fact]
    public void The_total_length_is_capped_at_254_and_the_local_part_at_64()
    {
        var domain = "@" + string.Join('.', Enumerable.Repeat(new string('d', 60), 3)) + ".com";
        var okLocal = new string('a', EmailAddress.MaxLocalLength);
        var longLocal = new string('a', EmailAddress.MaxLocalLength + 1);

        EmailAddress.TryNormalize(okLocal + domain, out _).ShouldBeTrue();
        EmailAddress.TryNormalize(longLocal + domain, out _).ShouldBeFalse();

        var exactly254 = new string('a', 64) + "@" + new string('b', 63) + "." + new string('c', 63) + "." + new string('d', 57) + ".com";
        exactly254.Length.ShouldBe(254);
        EmailAddress.TryNormalize(exactly254, out _).ShouldBeTrue();
        EmailAddress.TryNormalize(exactly254 + "x", out _).ShouldBeFalse();
        EmailAddress.TryNormalize("a@" + new string('b', 64) + ".com", out _).ShouldBeFalse();
    }
}

public sealed class RegistrationEmailTests
{
    private const string Password = "a long enough password";
    private static readonly AuthSettings Settings = new(new string('k', 48));

    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly IdentityService _identity;

    public RegistrationEmailTests() =>
        _identity = new IdentityService(new InMemoryCustomerStore(), new TokenIssuer(Settings, _clock), _clock, passwords: TestHashers.Fast);

    [Theory]
    [InlineData("<img/src=x/onerror=alert(1)>@example.com")]
    [InlineData("ana silva@example.com")]
    [InlineData("\"ana\"@example.com")]
    [InlineData("ana@exam\nple.com")]
    public async Task A_malicious_address_is_a_422_business_rule_and_creates_nothing(string email)
    {
        var result = await _identity.RegisterAsync(email, Password, CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("identity.invalid_email");
        result.Error.Type.ShouldBe(ErrorType.BusinessRule);
        (await _identity.LoginAsync(email, Password, null, CancellationToken.None)).Error.Code.ShouldBe("identity.invalid_credentials");
    }

    [Fact]
    public async Task Duplicates_are_refused_case_insensitively_and_ignoring_surrounding_space()
    {
        (await _identity.RegisterAsync("Ana@Example.com", Password, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        (await _identity.RegisterAsync("ANA@EXAMPLE.COM", Password, CancellationToken.None)).Error.Code.ShouldBe("identity.email_taken");
        (await _identity.RegisterAsync("  ana@example.com  ", Password, CancellationToken.None)).Error.Code.ShouldBe("identity.email_taken");
    }
}

public sealed class LoginEnumerationTests
{
    private const string Password = "a long enough password";
    private static readonly AuthSettings Settings = new(new string('k', 48));

    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryEmailSender _outbox = new();
    private readonly IdentityService _identity;

    public LoginEnumerationTests() =>
        _identity = new IdentityService(new InMemoryCustomerStore(), new TokenIssuer(Settings, _clock), _clock, emailSender: _outbox, passwords: TestHashers.Fast);

    private async Task<Error> Attempt(string email, int times, string password = "wrong password here")
    {
        Error last = default!;
        for (var i = 0; i < times; i++)
        {
            last = (await _identity.LoginAsync(email, password, null, CancellationToken.None)).Error;
        }

        return last;
    }

    [Fact]
    public async Task An_unknown_email_locks_after_the_same_number_of_failures_and_answers_like_a_real_locked_account()
    {
        await _identity.RegisterConfirmedAsync(_outbox, "ana@example.com", Password);

        var realFifth = await Attempt("ana@example.com", IdentityService.MaxFailedAttempts);
        var unknownFifth = await Attempt("ghost@example.com", IdentityService.MaxFailedAttempts);
        var realLocked = await Attempt("ana@example.com", 1);
        var unknownLocked = await Attempt("ghost@example.com", 1);

        unknownFifth.ShouldBe(realFifth);
        unknownLocked.ShouldBe(realLocked);
        unknownLocked.Code.ShouldBe("identity.locked");
        unknownLocked.Type.ShouldBe(ErrorType.TooManyRequests);
    }

    [Fact]
    public async Task Before_the_lock_a_real_and_an_unknown_email_answer_the_same_at_every_step()
    {
        await _identity.RegisterConfirmedAsync(_outbox, "ana@example.com", Password);

        for (var step = 1; step < IdentityService.MaxFailedAttempts; step++)
        {
            (await Attempt("ana@example.com", 1)).ShouldBe(await Attempt("ghost@example.com", 1));
        }
    }

    [Fact]
    public async Task The_unknown_lock_expires_like_the_real_one()
    {
        await Attempt("ghost@example.com", IdentityService.MaxFailedAttempts + 1);
        (await Attempt("ghost@example.com", 1)).Code.ShouldBe("identity.locked");

        _clock.Advance(IdentityService.LockFor + TimeSpan.FromSeconds(1));

        (await Attempt("ghost@example.com", 1)).Code.ShouldBe("identity.invalid_credentials");
    }

    [Fact]
    public void Tracking_unknown_emails_is_bounded_and_expired_locks_are_purged()
    {
        var tracker = new UnknownLoginTracker(_clock, 1, TimeSpan.FromMinutes(1), capacity: 3);
        for (var i = 0; i < 10; i++)
        {
            tracker.RecordFailure($"ghost{i}@example.com");
        }

        tracker.Count.ShouldBe(3);

        _clock.Advance(TimeSpan.FromMinutes(2));
        tracker.Purge(_clock.GetUtcNow()).ShouldBe(3);
        tracker.Count.ShouldBe(0);
    }

    [Fact]
    public async Task The_session_lifetime_is_configurable_and_reported_in_seconds()
    {
        var identity = new IdentityService(new InMemoryCustomerStore(), new TokenIssuer(Settings, _clock), _clock, sessionLifetime: TimeSpan.FromMinutes(5), emailSender: _outbox, passwords: TestHashers.Fast);
        await identity.RegisterConfirmedAsync(_outbox, "ana@example.com", Password);

        (await identity.LoginAsync("ana@example.com", Password, null, CancellationToken.None)).Value.ExpiresInSeconds.ShouldBe(300);
    }
}
