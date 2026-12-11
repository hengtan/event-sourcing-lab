using System.Collections.Concurrent;
using Lab.Auth;
using Lab.SharedKernel;
using Lab.Tenancy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Identity;

public sealed record Customer(
    Guid Id, string Email, string PasswordHash, string? TotpSecret, bool TotpEnabled, long LastTotpStep, int FailedAttempts, DateTimeOffset? LockedUntil, string TenantId = "default");

public interface ICustomerStore
{
    Task<bool> TryInsertAsync(Customer customer, CancellationToken ct);

    Task<Customer?> FindByEmailAsync(string email, CancellationToken ct);

    Task<Customer?> GetAsync(Guid id, CancellationToken ct);

    Task SaveAsync(Customer customer, CancellationToken ct);
}

public sealed class InMemoryCustomerStore : ICustomerStore
{
    private readonly ConcurrentDictionary<Guid, Customer> _byId = new();
    private readonly ConcurrentDictionary<string, Guid> _byEmail = new();

    public Task<bool> TryInsertAsync(Customer customer, CancellationToken ct)
    {
        if (!_byEmail.TryAdd(customer.Email, customer.Id))
        {
            return Task.FromResult(false);
        }

        _byId[customer.Id] = customer;
        return Task.FromResult(true);
    }

    public Task<Customer?> FindByEmailAsync(string email, CancellationToken ct) =>
        Task.FromResult(_byEmail.TryGetValue(email, out var id) ? _byId[id] : null);

    public Task<Customer?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(_byId.GetValueOrDefault(id));

    public Task SaveAsync(Customer customer, CancellationToken ct)
    {
        _byId[customer.Id] = customer;
        return Task.CompletedTask;
    }
}

public sealed record Session(string AccessToken, int ExpiresInSeconds, Guid CustomerId, string TenantId, string RefreshToken, int RefreshExpiresInSeconds);

public sealed record TotpEnrollment(string Secret, string OtpauthUri);

public sealed class IdentityService(
    ICustomerStore store,
    TokenIssuer issuer,
    TimeProvider time,
    TenantCatalog? tenantCatalog = null,
    TimeSpan? sessionLifetime = null,
    IRefreshTokenStore? refreshTokens = null,
    TimeSpan? refreshLifetime = null,
    ILogger<IdentityService>? logger = null)
{
    public const string EmailTakenCode = "identity.email_taken";

    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan LockFor = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan DefaultSessionLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DefaultRefreshLifetime = TimeSpan.FromHours(8);

    private static readonly string DummyHash = Passwords.Hash("not-a-real-password");

    private static readonly Error Invalid = Error.Unauthorized("identity.invalid_credentials", "The e-mail or the password is wrong.");

    private static readonly Error Locked = Error.TooManyRequests("identity.locked", "Too many failed attempts. Try again later.");

    private static readonly Error InvalidRefresh = Error.Unauthorized("identity.invalid_refresh_token", "The refresh token is invalid or expired. Sign in again.");

    private readonly IRefreshTokenStore _refreshTokens = refreshTokens ?? new InMemoryRefreshTokenStore(time);
    private readonly TimeSpan _refreshLifetime = refreshLifetime ?? DefaultRefreshLifetime;
    private readonly ILogger<IdentityService> _logger = logger ?? NullLogger<IdentityService>.Instance;
    private readonly TenantCatalog _tenants = tenantCatalog ?? TenantCatalog.Demo();
    private readonly TimeSpan _sessionLifetime = sessionLifetime ?? DefaultSessionLifetime;
    private readonly UnknownLoginTracker _unknown = new(time, MaxFailedAttempts, LockFor);

    public Task<Result<Guid>> RegisterAsync(string email, string password, CancellationToken ct) => RegisterAsync(email, password, null, ct);

    public async Task<Result<Guid>> RegisterAsync(string email, string password, string? tenant, CancellationToken ct)
    {
        var tenantId = string.IsNullOrWhiteSpace(tenant) ? TenantCatalog.DefaultTenant : tenant.Trim().ToLowerInvariant();
        if (_tenants.Find(tenantId) is null)
        {
            return Error.Validation("identity.unknown_tenant", $"The bank '{tenantId}' does not exist.");
        }

        if (!EmailAddress.TryNormalize(email, out var normalized))
        {
            return Error.BusinessRule("identity.invalid_email", "Send a valid e-mail address.");
        }

        if (password is null || password.Length < Passwords.MinimumLength || password.Length > 128)
        {
            return Error.Validation("identity.weak_password", $"The password needs {Passwords.MinimumLength} to 128 characters.");
        }

        var customer = new Customer(Guid.CreateVersion7(), normalized, Passwords.Hash(password), null, false, 0, 0, null, tenantId);
        return await store.TryInsertAsync(customer, ct)
            ? customer.Id
            : Error.Conflict(EmailTakenCode, "This e-mail is already registered.");
    }

    public async Task<Result<Session>> LoginAsync(string email, string password, string? totpCode, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var normalized = (email ?? string.Empty).Trim().ToLowerInvariant();
        var customer = await store.FindByEmailAsync(normalized, ct);
        if (customer is null)
        {
            if (_unknown.IsLocked(normalized))
            {
                return Locked;
            }

            Passwords.Verify(password ?? string.Empty, DummyHash);
            _unknown.RecordFailure(normalized);
            return Invalid;
        }

        if (customer.LockedUntil is { } until && until > now)
        {
            return Locked;
        }

        if (!Passwords.Verify(password ?? string.Empty, customer.PasswordHash))
        {
            await RecordFailureAsync(customer, now, ct);
            return Invalid;
        }

        var lastStep = customer.LastTotpStep;
        if (customer.TotpEnabled)
        {
            if (string.IsNullOrWhiteSpace(totpCode))
            {
                return Error.Unauthorized("identity.totp_required", "Send the six digit code from the authenticator app.");
            }

            if (Totp.Verify(customer.TotpSecret!, totpCode.Trim(), now, customer.LastTotpStep) is not { } step)
            {
                await RecordFailureAsync(customer, now, ct);
                return Invalid;
            }

            lastStep = step;
        }

        await store.SaveAsync(customer with { FailedAttempts = 0, LockedUntil = null, LastTotpStep = lastStep }, ct);
        return await IssueSessionAsync(customer, Guid.CreateVersion7(), now + _refreshLifetime, now, RefreshTokens.NewValue(), ct);
    }

    public async Task<Result<Session>> RefreshAsync(string? refreshToken, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var replacement = RefreshTokens.NewValue();
        var consumed = await _refreshTokens.ConsumeAsync(RefreshTokens.HashOf(refreshToken), RefreshTokens.HashOf(replacement), now, ct);
        if (consumed.Outcome != RefreshOutcome.Rotated || consumed.Token is not { } previous)
        {
            if (consumed.Token is { } reused)
            {
                await _refreshTokens.RevokeFamilyAsync(reused.FamilyId, ct);
                LabMetrics.RefreshAttempt("reused");
                _logger.LogWarning("Refresh token reuse detected: family {FamilyId} revoked.", reused.FamilyId);
            }
            else
            {
                await store.GetAsync(Guid.Empty, ct);
                LabMetrics.RefreshAttempt("rejected");
            }

            return InvalidRefresh;
        }

        var customer = await store.GetAsync(previous.CustomerId, ct);
        if (customer is null || customer.LockedUntil is { } until && until > now)
        {
            await _refreshTokens.RevokeFamilyAsync(previous.FamilyId, ct);
            LabMetrics.RefreshAttempt("denied");
            return InvalidRefresh;
        }

        LabMetrics.RefreshAttempt("rotated");
        return await IssueSessionAsync(customer, previous.FamilyId, previous.ExpiresAt, now, replacement, ct);
    }

    public async Task<bool> RevokeRefreshFamilyAsync(Guid customerId, string? refreshToken, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(refreshToken) || await _refreshTokens.FindAsync(RefreshTokens.HashOf(refreshToken), ct) is not { } found || found.CustomerId != customerId)
        {
            return false;
        }

        await _refreshTokens.RevokeFamilyAsync(found.FamilyId, ct);
        return true;
    }

    private async Task<Session> IssueSessionAsync(Customer customer, Guid familyId, DateTimeOffset refreshExpiresAt, DateTimeOffset now, string refreshValue, CancellationToken ct)
    {
        await _refreshTokens.InsertAsync(new RefreshToken(RefreshTokens.HashOf(refreshValue), familyId, customer.Id, customer.TenantId, now, refreshExpiresAt), ct);
        var token = issuer.Issue(customer.Id.ToString(), LabRoles.Customer, _sessionLifetime, customer.TenantId);
        return new Session(token.Value, (int)_sessionLifetime.TotalSeconds, customer.Id, customer.TenantId, refreshValue, Math.Max(1, (int)(refreshExpiresAt - now).TotalSeconds));
    }

    public IReadOnlyCollection<TenantSettings> Banks() => [.. _tenants.Ids.Where(id => id != TenantCatalog.DefaultTenant).Select(id => _tenants.Find(id)!)];

    public TenantSettings? Settings(string tenantId, string? product) => _tenants.Find(tenantId, product);

    public async Task<Result<Customer>> GetAsync(Guid id, CancellationToken ct) =>
        await store.GetAsync(id, ct) is { } customer ? customer : Error.NotFound("identity.not_found", "Customer not found.");

    public async Task<Result<TotpEnrollment>> EnrollTotpAsync(Guid id, CancellationToken ct)
    {
        if (await store.GetAsync(id, ct) is not { } customer)
        {
            return Error.NotFound("identity.not_found", "Customer not found.");
        }

        if (customer.TotpEnabled)
        {
            return Error.Conflict("identity.totp_already_enabled", "Two factor is already on for this account.");
        }

        var secret = Totp.NewSecret();
        await store.SaveAsync(customer with { TotpSecret = secret }, ct);
        return new TotpEnrollment(secret, Totp.Uri("Event Sourcing Lab", customer.Email, secret));
    }

    public async Task<Result> ConfirmTotpAsync(Guid id, string code, CancellationToken ct)
    {
        if (await store.GetAsync(id, ct) is not { } customer)
        {
            return Error.NotFound("identity.not_found", "Customer not found.");
        }

        if (customer.TotpSecret is null)
        {
            return Error.BusinessRule("identity.totp_not_started", "Start the enrollment first.");
        }

        if (Totp.Verify(customer.TotpSecret, (code ?? string.Empty).Trim(), time.GetUtcNow(), customer.LastTotpStep) is not { } step)
        {
            return Error.Validation("identity.totp_invalid", "That code is wrong or expired.");
        }

        await store.SaveAsync(customer with { TotpEnabled = true, LastTotpStep = step }, ct);
        return Result.Success();
    }

    private Task RecordFailureAsync(Customer customer, DateTimeOffset now, CancellationToken ct)
    {
        var failures = customer.FailedAttempts + 1;
        return store.SaveAsync(
            customer with { FailedAttempts = failures >= MaxFailedAttempts ? 0 : failures, LockedUntil = failures >= MaxFailedAttempts ? now + LockFor : customer.LockedUntil }, ct);
    }
}
