using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Identity.Host;

public sealed record PendingSweepSettings(TimeSpan MaxAge, TimeSpan Interval)
{
    public const int DefaultDays = 7;
    public const int DefaultIntervalMinutes = 60;
}

public static class AccountLifecycle
{
    public static PasswordResetSettings ResetSettings(IConfiguration configuration)
    {
        var minutes = configuration.GetValue("Auth:PasswordResetMinutes", (int)PasswordResetSettings.DefaultLifetime.TotalMinutes);
        if (minutes is < 5 or > 120)
        {
            throw new InvalidOperationException("Auth:PasswordResetMinutes must be between 5 and 120.");
        }

        var perHour = configuration.GetValue("Auth:PasswordResetMaxPerHour", PasswordResetSettings.Default.MaxRequestsPerWindow);
        if (perHour is < 1 or > 100)
        {
            throw new InvalidOperationException("Auth:PasswordResetMaxPerHour must be between 1 and 100.");
        }

        return new PasswordResetSettings(TimeSpan.FromMinutes(minutes), perHour, TimeSpan.FromHours(1));
    }

    /// <summary>The age limit must outlast any confirmation link, so an account the sweeper deletes can never hold a link that still works.</summary>
    public static PendingSweepSettings SweepSettings(IConfiguration configuration, EmailFlowSettings flow)
    {
        var days = configuration.GetValue("Auth:PendingAccountDays", PendingSweepSettings.DefaultDays);
        if (days is < 1 or > 365)
        {
            throw new InvalidOperationException("Auth:PendingAccountDays must be between 1 and 365.");
        }

        if (TimeSpan.FromDays(days) <= flow.ConfirmationLifetime)
        {
            throw new InvalidOperationException("Auth:PendingAccountDays must be longer than Auth:EmailConfirmationHours, or the sweep could delete an account whose link still works.");
        }

        var minutes = configuration.GetValue("Auth:PendingCleanupMinutes", PendingSweepSettings.DefaultIntervalMinutes);
        if (minutes is < 1 or > 1440)
        {
            throw new InvalidOperationException("Auth:PendingCleanupMinutes must be between 1 and 1440.");
        }

        return new PendingSweepSettings(TimeSpan.FromDays(days), TimeSpan.FromMinutes(minutes));
    }

    public static IServiceCollection AddPendingAccountSweeper(this IServiceCollection services, IConfiguration configuration, EmailFlowSettings flow)
    {
        var settings = SweepSettings(configuration, flow);
        services.AddSingleton(settings);
        services.AddHostedService<PendingAccountSweeper>();
        return services;
    }
}

/// <summary>Deletes pending accounts past the age limit once at start and then on every interval. Running it on several replicas at once is safe: each delete only matches documents that are still pending and still old.</summary>
public sealed class PendingAccountSweeper(IdentityService identity, PendingSweepSettings settings, TimeProvider time, ILogger<PendingAccountSweeper> logger) : BackgroundService
{
    public int Runs { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(settings.Interval, time);
        do
        {
            try
            {
                await identity.PurgePendingAccountsAsync(settings.MaxAge, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("The pending account sweep failed ({Error}); it runs again on the next tick.", ex.GetType().Name);
            }

            Runs++;
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
