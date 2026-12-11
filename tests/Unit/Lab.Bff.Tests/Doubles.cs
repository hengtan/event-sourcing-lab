using System.Collections.Concurrent;
using Lab.Bff;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Bff.Tests;

internal sealed class FakeClock : TimeProvider
{
    private long _offsetTicks;

    public DateTimeOffset Start { get; } = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Start + TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

    public void Advance(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);
}

internal sealed class FakeIdentity : IIdentityGateway
{
    private int _refreshCalls;
    private int _loginCalls;
    private int _counter;

    public const string Key = "unit-test-session-key-0123456789abcdef";

    public ConcurrentQueue<string> RefreshTokensSeen { get; } = new();

    public ConcurrentQueue<(string Access, string Refresh)> Revoked { get; } = new();

    public int RefreshCalls => Volatile.Read(ref _refreshCalls);

    public int LoginCalls => Volatile.Read(ref _loginCalls);

    public TimeSpan RefreshDelay { get; set; } = TimeSpan.Zero;

    public int AccessSeconds { get; set; } = 300;

    public int RefreshSeconds { get; set; } = 8 * 3600;

    public RefreshVerdict NextVerdict { get; set; } = RefreshVerdict.Renewed;

    public LoginOutcome? LoginReply { get; set; }

    public string? LastClientAddress { get; private set; }

    private IdentityTokens Tokens()
    {
        var n = Interlocked.Increment(ref _counter);
        return new IdentityTokens($"access-secret-{n}", AccessSeconds, Guid.Parse("11111111-1111-1111-1111-111111111111"), "default", $"refresh-secret-{n}", RefreshSeconds);
    }

    public Task<LoginOutcome> LoginAsync(string email, string password, string? totpCode, string? clientAddress, CancellationToken ct)
    {
        Interlocked.Increment(ref _loginCalls);
        LastClientAddress = clientAddress;
        return Task.FromResult(LoginReply ?? LoginOutcome.Granted(Tokens()));
    }

    public async Task<RefreshOutcome> RefreshAsync(string refreshToken, string? clientAddress, CancellationToken ct)
    {
        Interlocked.Increment(ref _refreshCalls);
        RefreshTokensSeen.Enqueue(refreshToken);
        if (RefreshDelay > TimeSpan.Zero)
        {
            await Task.Delay(RefreshDelay, ct);
        }

        return NextVerdict switch
        {
            RefreshVerdict.Renewed => RefreshOutcome.Renewed(Tokens()),
            RefreshVerdict.Rejected => RefreshOutcome.Rejected,
            _ => RefreshOutcome.Unavailable,
        };
    }

    public Task<bool> RevokeAsync(string accessToken, string refreshToken, CancellationToken ct)
    {
        Revoked.Enqueue((accessToken, refreshToken));
        return Task.FromResult(true);
    }
}

internal sealed class Rig
{
    public FakeClock Clock { get; } = new();

    public FakeIdentity Identity { get; } = new();

    public SessionCipher Cipher { get; } = new(FakeIdentity.Key);

    public InMemorySessionStore Store { get; }

    public SessionService Service { get; }

    public BffSettings Settings { get; }

    public Rig(ISessionStore? store = null, BffSettings? settings = null)
    {
        Settings = settings ?? new BffSettings(BffSettings.DefaultIdleTimeout, BffSettings.DefaultAbsoluteLifetime, BffSettings.DefaultRefreshLead, true, ["http://localhost:5173"], BffSettings.DefaultMaxRequestBodyBytes, TimeSpan.FromSeconds(30));
        Store = new InMemorySessionStore(new SessionCodec(Cipher), Clock);
        Service = new SessionService(store ?? Store, Identity, Settings, Clock, NullLogger<SessionService>.Instance);
    }

    public async Task<SessionRecord> SignInAsync(string? replacing = null)
    {
        var login = await Service.LoginAsync("ana@example.com", "a long enough password", null, "203.0.113.9", replacing, CancellationToken.None);
        return login.Session ?? throw new InvalidOperationException("login refused");
    }
}

internal sealed class DownStore : ISessionStore
{
    private static SessionStoreUnavailableException Down() => new("down");

    public Task CreateAsync(SessionRecord record, TimeSpan timeToLive, CancellationToken ct) => throw Down();

    public Task<SessionRecord?> GetAsync(string id, CancellationToken ct) => throw Down();

    public Task<bool> ReplaceAsync(SessionRecord next, long expectedVersion, TimeSpan timeToLive, CancellationToken ct) => throw Down();

    public Task<bool> TouchAsync(string id, DateTimeOffset seenAt, TimeSpan timeToLive, CancellationToken ct) => throw Down();

    public Task DeleteAsync(string id, CancellationToken ct) => throw Down();

    public Task<IAsyncDisposable?> TryLockAsync(string id, TimeSpan lease, CancellationToken ct) => throw Down();
}
