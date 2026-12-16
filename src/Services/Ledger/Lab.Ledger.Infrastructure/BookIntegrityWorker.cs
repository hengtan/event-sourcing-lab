using System.Globalization;
using Lab.Ledger.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// Runs <see cref="BookIntegrityCheck"/> once a day at Ledger:Integrity:DailyAtUtc (HH:mm, 03:00 by default), which opens an ops item for
/// every drifted account and unbalanced journal. Ledger:Integrity:Worker = false turns it off in a process. Every replica runs it, and the ops
/// item id makes a second run find the item instead of opening another. A failed pass is logged and the next day tries again. The log carries
/// counts only, never an account or an amount.
/// </summary>
public sealed partial class BookIntegrityWorker(
    IServiceScopeFactory scopes, TimeOnly dailyAtUtc, TimeProvider time, IConfiguration configuration, ILogger<BookIntegrityWorker> logger) : BackgroundService
{
    public static readonly TimeOnly DefaultDailyAtUtc = new(3, 0);

    /// <summary>The configured time of day, or the default. A value that is not HH:mm stops startup instead of silently never running.</summary>
    public static TimeOnly ReadDailyAtUtc(IConfiguration configuration)
    {
        var text = configuration["Ledger:Integrity:DailyAtUtc"];
        if (string.IsNullOrWhiteSpace(text))
        {
            return DefaultDailyAtUtc;
        }

        return TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? at
            : throw new InvalidOperationException($"Ledger:Integrity:DailyAtUtc must be a time of day as HH:mm in UTC, such as 03:00; it is '{text}'.");
    }

    /// <summary>The next time the check runs: today at <paramref name="at"/> UTC if that is still ahead, otherwise tomorrow.</summary>
    public static DateTimeOffset NextRun(DateTimeOffset now, TimeOnly at)
    {
        var today = new DateTimeOffset(DateOnly.FromDateTime(now.UtcDateTime).ToDateTime(at), TimeSpan.Zero);
        return today > now ? today : today.AddDays(1);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.Equals(configuration["Ledger:Integrity:Worker"], "false", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var now = time.GetUtcNow();
            try
            {
                await Task.Delay(NextRun(now, dailyAtUtc) - now, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var report = await scope.ServiceProvider.GetRequiredService<BookIntegrityCheck>().RunAsync(stoppingToken);
                if (report.Clean)
                {
                    LogClean(report.Tenants.Count);
                }
                else
                {
                    LogDrift(report.Drifts, report.Unbalanced, report.Tenants.Count(t => !t.Clean), report.Opened);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogPassFailed(ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Book integrity check: {Tenants} tenants, every balance matches its postings and every journal adds up to zero.")]
    private partial void LogClean(int tenants);

    [LoggerMessage(Level = LogLevel.Error, Message = "Book integrity check found {Drifts} drifted accounts and {Unbalanced} unbalanced journals in {Tenants} tenants and opened {Opened} new ops items.")]
    private partial void LogDrift(int drifts, int unbalanced, int tenants, int opened);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A book integrity check failed; it runs again tomorrow.")]
    private partial void LogPassFailed(Exception ex);
}
