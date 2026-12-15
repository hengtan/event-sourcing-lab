using Lab.Auth;
using Lab.SharedKernel;
using Microsoft.Extensions.Logging;

namespace Lab.Identity.Tests;

public sealed class RefreshTokenTests
{
    private const string Password = "a long enough password";
    private const string Email = "ana@example.com";
    private static readonly AuthSettings Settings = new(new string('k', 48));

    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryCustomerStore _customers = new();
    private readonly InMemoryRefreshTokenStore _refreshes;
    private readonly CapturingLogger _log = new();
    private readonly InMemoryEmailSender _outbox = new();
    private readonly IdentityService _identity;

    public RefreshTokenTests()
    {
        _refreshes = new InMemoryRefreshTokenStore(_clock);
        _identity = Build(_customers);
    }

    private IdentityService Build(ICustomerStore customers) =>
        new(customers, new TokenIssuer(Settings, _clock), _clock, null, null, _refreshes, null, _log, _outbox);

    private async Task<Session> LoginAsync(IdentityService? identity = null, string email = Email)
    {
        identity ??= _identity;
        await identity.RegisterConfirmedAsync(_outbox, email, Password);
        return (await identity.LoginAsync(email, Password, null, CancellationToken.None)).Value;
    }

    private Task<Result<Session>> RefreshAsync(string? token, IdentityService? identity = null) =>
        (identity ?? _identity).RefreshAsync(token, CancellationToken.None);

    [Fact]
    public async Task A_login_hands_out_an_opaque_256_bit_refresh_token_that_lives_eight_hours()
    {
        var session = await LoginAsync();

        session.RefreshToken.Length.ShouldBe(43);
        session.RefreshToken.ShouldMatch("^[A-Za-z0-9_-]{43}$");
        session.RefreshExpiresInSeconds.ShouldBe(8 * 3600);
        session.ExpiresInSeconds.ShouldBe(300);
    }

    [Fact]
    public async Task Two_logins_never_share_a_refresh_token_or_a_family()
    {
        var first = await LoginAsync();
        var second = (await _identity.LoginAsync(Email, Password, null, CancellationToken.None)).Value;

        second.RefreshToken.ShouldNotBe(first.RefreshToken);
        _refreshes.Snapshot().Select(t => t.FamilyId).Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public async Task The_store_keeps_only_the_hash_and_the_raw_token_appears_nowhere_in_it()
    {
        var session = await LoginAsync();
        var rotated = (await RefreshAsync(session.RefreshToken)).Value;

        foreach (var stored in _refreshes.Snapshot())
        {
            stored.ToString().ShouldNotContain(session.RefreshToken);
            stored.ToString().ShouldNotContain(rotated.RefreshToken);
            stored.Hash.ShouldMatch("^[0-9a-f]{64}$");
        }

        _refreshes.Snapshot().Select(t => t.Hash).ShouldBe([RefreshTokens.HashOf(session.RefreshToken), RefreshTokens.HashOf(rotated.RefreshToken)], ignoreOrder: true);
        (await _refreshes.FindAsync(session.RefreshToken, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task Refreshing_rotates_both_tokens_marks_the_old_one_used_and_keeps_the_family_and_the_absolute_expiry()
    {
        var first = await LoginAsync();
        _clock.Advance(TimeSpan.FromMinutes(4));

        var second = (await RefreshAsync(first.RefreshToken)).Value;

        second.RefreshToken.ShouldNotBe(first.RefreshToken);
        second.AccessToken.ShouldNotBe(first.AccessToken);
        second.CustomerId.ShouldBe(first.CustomerId);
        second.ExpiresInSeconds.ShouldBe(300);
        second.RefreshExpiresInSeconds.ShouldBe(8 * 3600 - 4 * 60);
        var old = (await _refreshes.FindAsync(RefreshTokens.HashOf(first.RefreshToken), CancellationToken.None))!;
        var current = (await _refreshes.FindAsync(RefreshTokens.HashOf(second.RefreshToken), CancellationToken.None))!;
        old.UsedAt.ShouldBe(_clock.GetUtcNow());
        old.ReplacedBy.ShouldBe(current.Hash);
        current.UsedAt.ShouldBeNull();
        current.FamilyId.ShouldBe(old.FamilyId);
        current.ExpiresAt.ShouldBe(old.ExpiresAt);
    }

    [Fact]
    public async Task A_chain_of_rotations_never_extends_the_absolute_lifetime()
    {
        var session = await LoginAsync();
        var start = _clock.GetUtcNow();
        for (var i = 0; i < 90; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(5));
            session = (await RefreshAsync(session.RefreshToken)).Value;
        }

        session.RefreshExpiresInSeconds.ShouldBe(8 * 3600 - 90 * 5 * 60);
        _clock.Advance(TimeSpan.FromMinutes(31));
        (await RefreshAsync(session.RefreshToken)).IsFailure.ShouldBeTrue();
        _clock.GetUtcNow().ShouldBeGreaterThan(start + TimeSpan.FromHours(8));
    }

    [Fact]
    public async Task Presenting_a_spent_token_revokes_the_whole_family_including_the_newest_token()
    {
        var first = await LoginAsync();
        var second = (await RefreshAsync(first.RefreshToken)).Value;
        var third = (await RefreshAsync(second.RefreshToken)).Value;

        var replay = await RefreshAsync(first.RefreshToken);

        replay.Error.Code.ShouldBe("identity.invalid_refresh_token");
        (await RefreshAsync(third.RefreshToken)).Error.Code.ShouldBe("identity.invalid_refresh_token");
        (await RefreshAsync(second.RefreshToken)).Error.Code.ShouldBe("identity.invalid_refresh_token");
        _refreshes.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Reuse_in_one_family_leaves_the_same_customers_other_login_alone()
    {
        var phone = await LoginAsync();
        var laptop = (await _identity.LoginAsync(Email, Password, null, CancellationToken.None)).Value;
        var rotated = (await RefreshAsync(phone.RefreshToken)).Value;
        await RefreshAsync(phone.RefreshToken);

        (await RefreshAsync(rotated.RefreshToken)).IsFailure.ShouldBeTrue();
        (await RefreshAsync(laptop.RefreshToken)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Reuse_logs_a_warning_with_the_family_id_and_never_the_token()
    {
        var first = await LoginAsync();
        var second = (await RefreshAsync(first.RefreshToken)).Value;
        var family = _refreshes.Snapshot().First().FamilyId;

        await RefreshAsync(first.RefreshToken);

        var warnings = _log.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        warnings.Count.ShouldBe(1);
        warnings[0].Message.ShouldContain(family.ToString());
        _log.Entries.ShouldAllBe(e => !e.Message.Contains(first.RefreshToken) && !e.Message.Contains(second.RefreshToken) && !e.Message.Contains(RefreshTokens.HashOf(first.RefreshToken)));
    }

    [Fact]
    public async Task Unknown_expired_and_reused_tokens_all_get_exactly_the_same_error()
    {
        var spent = await LoginAsync();
        await RefreshAsync(spent.RefreshToken);
        var reused = await RefreshAsync(spent.RefreshToken);
        var unknown = await RefreshAsync(RefreshTokens.NewValue());
        var empty = await RefreshAsync(string.Empty);
        var missing = await RefreshAsync(null);
        var huge = await RefreshAsync(new string('a', 100_000));
        var aging = (await _identity.LoginAsync(Email, Password, null, CancellationToken.None)).Value;
        _clock.Advance(TimeSpan.FromHours(8) + TimeSpan.FromSeconds(1));
        var expired = await RefreshAsync(aging.RefreshToken);

        foreach (var outcome in new[] { reused, empty, missing, huge, expired })
        {
            outcome.IsFailure.ShouldBeTrue();
            outcome.Error.ShouldBe(unknown.Error);
        }

        unknown.Error.Type.ShouldBe(ErrorType.Unauthorized);
    }

    [Fact]
    public async Task A_token_one_second_before_its_expiry_still_works_and_at_the_expiry_it_does_not()
    {
        var session = await LoginAsync();
        var other = (await _identity.LoginAsync(Email, Password, null, CancellationToken.None)).Value;

        _clock.Advance(TimeSpan.FromHours(8) - TimeSpan.FromSeconds(1));
        (await RefreshAsync(session.RefreshToken)).IsSuccess.ShouldBeTrue();

        _clock.Advance(TimeSpan.FromSeconds(1));
        (await RefreshAsync(other.RefreshToken)).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task Two_refreshes_racing_with_the_same_token_let_exactly_one_win()
    {
        for (var round = 0; round < 25; round++)
        {
            var session = await LoginAsync(email: $"racer-{round}@example.com");
            using var gate = new ManualResetEventSlim(false);
            var attempts = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
            {
                gate.Wait();
                return await RefreshAsync(session.RefreshToken);
            })).ToArray();

            gate.Set();
            var results = await Task.WhenAll(attempts);

            results.Count(r => r.IsSuccess).ShouldBe(1);
            results.Where(r => r.IsFailure).ShouldAllBe(r => r.Error.Code == "identity.invalid_refresh_token");
        }
    }

    [Fact]
    public async Task After_a_lost_race_the_family_is_revoked_when_the_loser_arrives_after_the_winner()
    {
        var session = await LoginAsync();
        var winner = (await RefreshAsync(session.RefreshToken)).Value;

        (await RefreshAsync(session.RefreshToken)).IsFailure.ShouldBeTrue();

        (await RefreshAsync(winner.RefreshToken)).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task A_locked_customer_cannot_refresh_and_stays_signed_out_after_the_lock_ends()
    {
        var session = await LoginAsync();
        for (var i = 0; i < IdentityService.MaxFailedAttempts; i++)
        {
            await _identity.LoginAsync(Email, "wrong password here", null, CancellationToken.None);
        }

        var locked = await RefreshAsync(session.RefreshToken);

        locked.Error.Code.ShouldBe("identity.invalid_refresh_token");
        _clock.Advance(IdentityService.LockFor + TimeSpan.FromSeconds(1));
        (await RefreshAsync(session.RefreshToken)).IsFailure.ShouldBeTrue();
        (await _identity.LoginAsync(Email, Password, null, CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task A_removed_customer_cannot_refresh()
    {
        var customers = new RemovableCustomerStore(_customers);
        var identity = Build(customers);
        var session = await LoginAsync(identity);
        customers.Remove(session.CustomerId);

        var result = await RefreshAsync(session.RefreshToken, identity);

        result.Error.Code.ShouldBe("identity.invalid_refresh_token");
        _refreshes.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Logout_with_the_refresh_token_revokes_its_family_and_only_for_its_owner()
    {
        var ana = await LoginAsync();
        var bob = await LoginAsync(email: "bob@example.com");

        (await _identity.RevokeRefreshFamilyAsync(bob.CustomerId, ana.RefreshToken, CancellationToken.None)).ShouldBeFalse();
        (await RefreshAsync(ana.RefreshToken)).IsSuccess.ShouldBeTrue();

        var current = (await RefreshAsync(bob.RefreshToken)).Value;
        (await _identity.RevokeRefreshFamilyAsync(bob.CustomerId, current.RefreshToken, CancellationToken.None)).ShouldBeTrue();

        (await RefreshAsync(current.RefreshToken)).IsFailure.ShouldBeTrue();
        (await _identity.RevokeRefreshFamilyAsync(bob.CustomerId, null, CancellationToken.None)).ShouldBeFalse();
        (await _identity.RevokeRefreshFamilyAsync(bob.CustomerId, "unknown", CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task The_refresh_lifetime_follows_configuration()
    {
        var identity = new IdentityService(_customers, new TokenIssuer(Settings, _clock), _clock, null, TimeSpan.FromMinutes(2), _refreshes, TimeSpan.FromHours(3), null, _outbox, passwords: TestHashers.Fast);

        var session = await LoginAsync(identity);

        session.ExpiresInSeconds.ShouldBe(120);
        session.RefreshExpiresInSeconds.ShouldBe(3 * 3600);
    }

    private sealed class RemovableCustomerStore(ICustomerStore inner) : ICustomerStore
    {
        private readonly HashSet<Guid> _removed = [];

        public void Remove(Guid id) => _removed.Add(id);

        public Task<bool> TryInsertAsync(Customer customer, CancellationToken ct) => inner.TryInsertAsync(customer, ct);

        public Task<Customer?> FindByEmailAsync(string email, CancellationToken ct) => inner.FindByEmailAsync(email, ct);

        public Task<Customer?> GetAsync(Guid id, CancellationToken ct) => _removed.Contains(id) ? Task.FromResult<Customer?>(null) : inner.GetAsync(id, ct);

        public Task SaveAsync(Customer customer, CancellationToken ct) => inner.SaveAsync(customer, ct);

        public Task<bool> ChangePasswordAsync(Customer customer, DateTimeOffset? expectedPasswordChangedAt, CancellationToken ct) => inner.ChangePasswordAsync(customer, expectedPasswordChangedAt, ct);

        public Task<int> DeletePendingOlderThanAsync(DateTimeOffset cutoff, DateTimeOffset now, CancellationToken ct) => inner.DeletePendingOlderThanAsync(cutoff, now, ct);
    }

    private sealed class CapturingLogger : ILogger<IdentityService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
