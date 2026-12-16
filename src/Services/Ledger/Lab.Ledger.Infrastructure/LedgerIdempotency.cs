using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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

    Task CompleteAsync(IdempotencyOwner owner, Guid token, StoredResponse response, CancellationToken ct);

    /// <summary>
    /// Gives the key back after a failure. A reservation that already posted a journal is kept, with its lease ended, so the key never
    /// forgets money it moved and the next retry takes it over at once.
    /// </summary>
    Task ReleaseAsync(IdempotencyOwner owner, Guid token, CancellationToken ct);

    /// <summary>Deletes completed keys whose retention ended before <paramref name="now"/>, at most <paramref name="max"/>. Never a key in progress.</summary>
    Task<int> SweepAsync(DateTimeOffset now, int max, CancellationToken ct);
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

/// <summary>The record of a single process, for tests and the in-memory mode. It has the same rules as the Postgres one and forgets everything on restart.</summary>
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

    public Task CompleteAsync(IdempotencyOwner owner, Guid token, StoredResponse response, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (_rows.TryGetValue(owner, out var row) && row.Token == token && row.Response is null)
            {
                _rows[owner] = row with { Response = response, ExpiresAt = now + options.Retention };
            }
        }

        return Task.CompletedTask;
    }

    public Task ReleaseAsync(IdempotencyOwner owner, Guid token, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_rows.TryGetValue(owner, out var row) && row.Token == token && row.Response is null)
            {
                _rows.Remove(owner);
            }
        }

        return Task.CompletedTask;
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
