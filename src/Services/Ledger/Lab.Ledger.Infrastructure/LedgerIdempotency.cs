using Lab.Ledger.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Ledger.Infrastructure;

/// <summary>The tenant and the caller that sent a key, the route it was sent to and the key itself. Two owners never share a record.</summary>
public sealed record IdempotencyOwner(string TenantId, string Caller, string Route, string Key);

/// <summary>The response as it went out the first time: status, Location, content type and the exact body bytes.</summary>
public sealed record StoredResponse(int Status, string? Location, string? ContentType, byte[] Body);

public enum ReservationState { Started, InProgress, Completed, PayloadMismatch }

/// <summary>
/// <paramref name="Token"/> names the reservation a <see cref="ReservationState.Started"/> caller now holds; completing or releasing it only
/// works with that token, so a request whose lease ran out cannot overwrite the one that took the key over.
/// </summary>
public sealed record Reservation(ReservationState State, Guid Token, StoredResponse? Response = null, TimeSpan? RetryAfter = null);

/// <summary>
/// <paramref name="Retention"/> is how long a completed key keeps answering with its first response, <paramref name="Lease"/> how long a
/// reservation in progress blocks a retry before another request may take it over (a process that died while holding it never answers),
/// and <paramref name="SweepEvery"/> how often the sweeper deletes completed keys past their retention.
/// </summary>
public sealed record LedgerIdempotencyOptions(TimeSpan Retention, TimeSpan Lease, TimeSpan SweepEvery, int SweepBatch)
{
    public static readonly LedgerIdempotencyOptions Default = new(TimeSpan.FromDays(30), TimeSpan.FromSeconds(30), TimeSpan.FromHours(1), 500);

    public static LedgerIdempotencyOptions From(IConfiguration configuration) => new(
        TimeSpan.FromDays(configuration.GetValue("Ledger:Idempotency:RetentionDays", Default.Retention.TotalDays)),
        TimeSpan.FromSeconds(configuration.GetValue("Ledger:Idempotency:LeaseSeconds", Default.Lease.TotalSeconds)),
        TimeSpan.FromMinutes(configuration.GetValue("Ledger:Idempotency:SweepMinutes", Default.SweepEvery.TotalMinutes)),
        configuration.GetValue("Ledger:Idempotency:SweepBatch", Default.SweepBatch));
}

/// <summary>
/// The durable Idempotency-Key record of the Ledger's money routes. A key is reserved before the route runs, keeps the journals posted under
/// it, and stores the full response once the route succeeds, so a retry gets the same bytes back even from a process that never saw the
/// first request. See docs/LEDGER.md.
/// </summary>
public interface ILedgerIdempotencyStore
{
    Task<Reservation> ReserveAsync(IdempotencyOwner owner, string requestHash, CancellationToken ct);

    /// <summary>
    /// Stores the response on the reservation <paramref name="token"/> holds. False when the reservation is no longer this request's: another
    /// request took the key over after the lease ran out, and only what the key holds now may answer.
    /// </summary>
    Task<bool> CompleteAsync(IdempotencyOwner owner, Guid token, StoredResponse response, CancellationToken ct);

    /// <summary>
    /// Gives the key back after a failure. A reservation that already posted a journal is kept, with its lease ended, so the key never
    /// forgets money it moved and the next retry takes it over at once. False when the reservation was no longer this request's.
    /// </summary>
    Task<bool> ReleaseAsync(IdempotencyOwner owner, Guid token, CancellationToken ct);

    /// <summary>Pushes the lease of a reservation in progress one full lease ahead. False when the reservation is no longer this request's.</summary>
    Task<bool> RenewAsync(IdempotencyOwner owner, Guid token, CancellationToken ct);

    /// <summary>
    /// What the key answers now, without taking it: <see cref="ReservationState.Completed"/> with the stored response,
    /// <see cref="ReservationState.PayloadMismatch"/>, or <see cref="ReservationState.InProgress"/> with the time left on whoever holds it.
    /// </summary>
    Task<Reservation> InspectAsync(IdempotencyOwner owner, string requestHash, CancellationToken ct);

    /// <summary>Deletes completed keys whose retention ended before <paramref name="now"/>, at most <paramref name="max"/>. Never a key in progress.</summary>
    Task<int> SweepAsync(DateTimeOffset now, int max, CancellationToken ct);

    /// <summary>The journals posted under a key, across every attempt that held it: what the key already moved. Null when the key has no record.</summary>
    Task<IReadOnlyList<string>?> JournalsOfAsync(IdempotencyOwner owner, CancellationToken ct);
}

/// <summary>
/// The reservation the current request holds. The Postgres book records every journal it posts under this reservation inside the same
/// transaction as the journal, and refuses the journal when the reservation is no longer this request's.
/// </summary>
public static class LedgerIdempotencyContext
{
    private static readonly AsyncLocal<(IdempotencyOwner Owner, Guid Token)?> Active = new();

    public static (IdempotencyOwner Owner, Guid Token)? Current => Active.Value;

    public static IDisposable Enter(IdempotencyOwner owner, Guid token)
    {
        var previous = Active.Value;
        Active.Value = (owner, token);
        return new Exit(previous);
    }

    private sealed class Exit((IdempotencyOwner, Guid)? previous) : IDisposable
    {
        public void Dispose() => Active.Value = previous;
    }
}

/// <summary>
/// What the key of the request now running already posted, read from the key's own record. The record takes a reference only when the
/// journal was inserted under this key, in the journal's transaction, and keeps it when another request takes the key over, so a reference
/// found here is money this key moved, in this attempt or in one that died before it answered. Outside a keyed request nothing is listed.
/// </summary>
public sealed class ReservationJournals(ILedgerIdempotencyStore store) : IKeyJournals
{
    public async Task<bool> PostedAsync(string reference, CancellationToken ct) =>
        LedgerIdempotencyContext.Current is { } held && await store.JournalsOfAsync(held.Owner, ct) is { } posted && posted.Contains(reference);
}

/// <summary>
/// The record of a single process, for tests and the in-memory mode. It reserves, completes, renews and sweeps like the Postgres one and forgets
/// everything on restart. The in-memory book records no journal on the key, so a release here always gives the key back.
/// </summary>
public sealed class InMemoryLedgerIdempotencyStore(TimeProvider time, LedgerIdempotencyOptions options) : ILedgerIdempotencyStore
{
    private sealed record Row(string Hash, Guid Token, DateTimeOffset LockedUntil, StoredResponse? Response, DateTimeOffset? ExpiresAt);

    private readonly object _gate = new();
    private readonly Dictionary<IdempotencyOwner, Row> _rows = [];

    public Task<Reservation> ReserveAsync(IdempotencyOwner owner, string requestHash, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (!_rows.TryGetValue(owner, out var row) || (row.ExpiresAt is { } expires && expires <= now))
            {
                return Task.FromResult(Take(owner, requestHash, now));
            }

            if (row.Hash != requestHash)
            {
                return Task.FromResult(new Reservation(ReservationState.PayloadMismatch, Guid.Empty));
            }

            if (row.Response is not null)
            {
                return Task.FromResult(new Reservation(ReservationState.Completed, row.Token, row.Response));
            }

            return Task.FromResult(row.LockedUntil > now
                ? new Reservation(ReservationState.InProgress, row.Token, RetryAfter: row.LockedUntil - now)
                : Take(owner, requestHash, now));
        }
    }

    private Reservation Take(IdempotencyOwner owner, string requestHash, DateTimeOffset now)
    {
        var token = Guid.NewGuid();
        _rows[owner] = new Row(requestHash, token, now + options.Lease, null, null);
        return new Reservation(ReservationState.Started, token);
    }

    public Task<bool> CompleteAsync(IdempotencyOwner owner, Guid token, StoredResponse response, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (!Holds(owner, token, out var row))
            {
                return Task.FromResult(false);
            }

            _rows[owner] = row with { Response = response, ExpiresAt = now + options.Retention };
            return Task.FromResult(true);
        }
    }

    public Task<bool> ReleaseAsync(IdempotencyOwner owner, Guid token, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(Holds(owner, token, out _) && _rows.Remove(owner));
        }
    }

    public Task<bool> RenewAsync(IdempotencyOwner owner, Guid token, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (!Holds(owner, token, out var row))
            {
                return Task.FromResult(false);
            }

            _rows[owner] = row with { LockedUntil = now + options.Lease };
            return Task.FromResult(true);
        }
    }

    public Task<Reservation> InspectAsync(IdempotencyOwner owner, string requestHash, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            return Task.FromResult(_rows.TryGetValue(owner, out var row)
                ? LedgerIdempotencyAnswers.Inspect(row.Hash, row.Token, row.Response, row.LockedUntil, requestHash, now)
                : LedgerIdempotencyAnswers.Unknown);
        }
    }

    private bool Holds(IdempotencyOwner owner, Guid token, out Row row) =>
        _rows.TryGetValue(owner, out row!) && row.Token == token && row.Response is null;

    public Task<IReadOnlyList<string>?> JournalsOfAsync(IdempotencyOwner owner, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<string>?>(_rows.ContainsKey(owner) ? [] : null);
        }
    }

    public Task<int> SweepAsync(DateTimeOffset now, int max, CancellationToken ct)
    {
        lock (_gate)
        {
            var expired = _rows.Where(r => r.Value.ExpiresAt is { } at && at <= now).Take(max).Select(r => r.Key).ToList();
            expired.ForEach(owner => _rows.Remove(owner));
            return Task.FromResult(expired.Count);
        }
    }
}

/// <summary>How a key that a request no longer holds answers it, the same for every store.</summary>
public static class LedgerIdempotencyAnswers
{
    /// <summary>The shortest Retry-After a request that lost its key is told to wait.</summary>
    public static readonly TimeSpan MinimumRetryAfter = TimeSpan.FromSeconds(1);

    /// <summary>The key is gone: nobody holds it now, so the caller may repeat the request at once.</summary>
    public static readonly Reservation Unknown = new(ReservationState.InProgress, Guid.Empty, RetryAfter: MinimumRetryAfter);

    public static Reservation Inspect(string hash, Guid token, StoredResponse? response, DateTimeOffset lockedUntil, string requestHash, DateTimeOffset now) =>
        hash != requestHash ? new Reservation(ReservationState.PayloadMismatch, Guid.Empty)
        : response is not null ? new Reservation(ReservationState.Completed, token, response)
        : new Reservation(ReservationState.InProgress, token, RetryAfter: lockedUntil - now > MinimumRetryAfter ? lockedUntil - now : MinimumRetryAfter);
}

/// <summary>
/// Renews a reservation every third of its lease while the route runs, so a request that is slow but alive keeps its key and a retry gets 409
/// instead of running beside it. Only a holder that stops renewing (a dead process, or one that cannot reach the store for a whole lease) loses
/// the key. Disposing it stops the renewals before the key is completed or released.
/// </summary>
public sealed class LeaseHeartbeat : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    private LeaseHeartbeat(ILedgerIdempotencyStore store, IdempotencyOwner owner, Guid token, TimeSpan lease, TimeProvider time) =>
        _loop = RenewAsync(store, owner, token, lease / 3, time, _stop.Token);

    public static LeaseHeartbeat Start(ILedgerIdempotencyStore store, IdempotencyOwner owner, Guid token, TimeSpan lease, TimeProvider time) =>
        new(store, owner, token, lease, time);

    private static async Task RenewAsync(ILedgerIdempotencyStore store, IdempotencyOwner owner, Guid token, TimeSpan every, TimeProvider time, CancellationToken stop)
    {
        try
        {
            do
            {
                await Task.Delay(every, time, stop);
            }
            while (await StillHeldAsync(store, owner, token, stop));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return;
        }
    }

    /// <summary>A renewal that fails is tried again on the next beat: the reservation stays this request's until another one takes it over.</summary>
    private static async Task<bool> StillHeldAsync(ILedgerIdempotencyStore store, IdempotencyOwner owner, Guid token, CancellationToken stop)
    {
        try
        {
            return await store.RenewAsync(owner, token, stop);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        _stop.Dispose();
    }
}

/// <summary>Deletes completed keys past their retention, in batches, on every pass. Keys in progress are never touched.</summary>
public sealed partial class LedgerIdempotencySweeper(
    ILedgerIdempotencyStore store, LedgerIdempotencyOptions options, TimeProvider time, IConfiguration configuration, ILogger<LedgerIdempotencySweeper> logger)
    : BackgroundService
{
    public async Task<int> SweepOnceAsync(CancellationToken ct)
    {
        var total = 0;
        int swept;
        do
        {
            swept = await store.SweepAsync(time.GetUtcNow(), options.SweepBatch, ct);
            total += swept;
        }
        while (swept == options.SweepBatch && !ct.IsCancellationRequested);

        return total;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.Equals(configuration["Ledger:Idempotency:Sweeper"], "false", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await SweepOnceAsync(stoppingToken) is > 0 and var swept)
                {
                    LogSwept(swept);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogPassFailed(ex);
            }

            try
            {
                await Task.Delay(options.SweepEvery, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Swept {Count} idempotency keys past their retention.")]
    private partial void LogSwept(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An idempotency sweep failed; the next pass will try again.")]
    private partial void LogPassFailed(Exception ex);
}

public static class LedgerIdempotencyRegistration
{
    public static IServiceCollection AddLedgerIdempotency(this IServiceCollection services, IConfiguration configuration, bool postgres)
    {
        services.AddSingleton(LedgerIdempotencyOptions.From(configuration));
        if (postgres)
        {
            services.AddSingleton<ILedgerIdempotencyStore>(sp => new PostgresLedgerIdempotencyStore(
                sp.GetRequiredService<Npgsql.NpgsqlDataSource>(), sp.GetService<TimeProvider>() ?? TimeProvider.System, sp.GetRequiredService<LedgerIdempotencyOptions>()));
            services.Replace(ServiceDescriptor.Singleton<IKeyJournals>(sp => new ReservationJournals(sp.GetRequiredService<ILedgerIdempotencyStore>())));
        }
        else
        {
            services.AddSingleton<ILedgerIdempotencyStore>(sp => new InMemoryLedgerIdempotencyStore(
                sp.GetService<TimeProvider>() ?? TimeProvider.System, sp.GetRequiredService<LedgerIdempotencyOptions>()));
        }

        services.AddSingleton(sp => new LedgerIdempotencySweeper(
            sp.GetRequiredService<ILedgerIdempotencyStore>(), sp.GetRequiredService<LedgerIdempotencyOptions>(), sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<ILogger<LedgerIdempotencySweeper>>()));
        services.AddHostedService(sp => sp.GetRequiredService<LedgerIdempotencySweeper>());
        return services;
    }
}
