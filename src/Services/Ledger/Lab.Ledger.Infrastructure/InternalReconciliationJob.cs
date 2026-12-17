using Lab.Ledger.Application;
using Lab.Tenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Ledger.Infrastructure;

public static class InternalReconciliationSettings
{
    /// <summary>
    /// Ledger:InternalReconciliation:GraceSeconds (300 by default) is how long an aggregate must stay still before a divergence on it counts.
    /// Ledger:InternalReconciliation:IntervalSeconds turns the scheduled job on; without it, or at zero, only <c>make reconcile-internal</c> runs it.
    /// </summary>
    public static InternalReconciliationOptions Read(IConfiguration configuration) => new(
        TimeSpan.FromSeconds(Math.Max(0, configuration.GetValue("Ledger:InternalReconciliation:GraceSeconds", InternalReconciliationOptions.Default.Grace.TotalSeconds))),
        TimeSpan.FromSeconds(Math.Max(0, configuration.GetValue("Ledger:InternalReconciliation:IntervalSeconds", 0d))));

    public static IServiceCollection AddInternalReconciliation(this IServiceCollection services, IConfiguration configuration)
    {
        services.RemoveAll<InternalReconciliationOptions>();
        services.AddSingleton(Read(configuration));
        return services.AddHostedService<InternalReconciliationWorker>();
    }

    /// <summary>One line per tenant with the count of each kind, then one line per divergence with what was done about it.</summary>
    public static async Task WriteAsync(IReadOnlyList<InternalReconciliationReport> reports, TextWriter output)
    {
        foreach (var report in reports)
        {
            var kinds = string.Join(' ', Enum.GetValues<Lab.Ledger.Domain.InternalDivergenceKind>().Select(k => $"{k}={report.Count(k)}"));
            await output.WriteLineAsync(
                $"{report.TenantId}\taggregates={report.Aggregates} journals={report.Journals} {kinds} adopted={report.Adopted} opened={report.Opened} closed={report.Converged}");
            foreach (var finding in report.Findings)
            {
                await output.WriteLineAsync($"\t{finding.Action}\t{finding.Divergence.Kind}\t{finding.Divergence.Reference}\t{finding.Stream}");
            }
        }
    }
}

/// <summary>
/// Runs the internal reconciliation for every tenant of the catalog on Ledger:InternalReconciliation:IntervalSeconds. Every replica may run
/// it: an adoption goes through the aggregate's expected revision and an ops item never opens twice, so two runs at once change nothing more than one.
/// </summary>
public sealed partial class InternalReconciliationWorker(
    IServiceScopeFactory scopes, InternalReconciliationOptions options, TenantCatalog tenants, ILogger<InternalReconciliationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Interval <= TimeSpan.Zero)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(options.Interval, stoppingToken);
                await using var scope = scopes.CreateAsyncScope();
                foreach (var report in await scope.ServiceProvider.GetRequiredService<InternalReconciliationService>().RunAsync(tenants.Ids, stoppingToken))
                {
                    if (report.Findings.Count > 0)
                    {
                        LogDivergent(report.TenantId, report.Findings.Count, report.Adopted, report.Opened);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                LogPassFailed(ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The internal reconciliation of tenant {Tenant} found {Divergences} divergences: {Adopted} adopted, {Opened} new ops items.")]
    private partial void LogDivergent(string tenant, int divergences, int adopted, int opened);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An internal reconciliation pass failed; the next pass will try again.")]
    private partial void LogPassFailed(Exception ex);
}

/// <summary>
/// <c>reconcile-internal</c>, run from the Ledger binary with the same configuration as the service (<c>make reconcile-internal</c>). It runs
/// once for every tenant and prints the summary. Exit code 0 means nothing is left for a person, 2 means at least one divergence is an ops item
/// or still inside the grace period.
/// </summary>
public static class InternalReconciliationCommand
{
    public static async Task<int> RunAsync(IConfiguration configuration, TextWriter output, CancellationToken ct)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(TenantCatalog.From(configuration));
        services.AddLedgerApplication();
        services.AddLedgerInfrastructure(configuration);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var reports = await scope.ServiceProvider.GetRequiredService<InternalReconciliationService>()
            .RunAsync(provider.GetRequiredService<TenantCatalog>().Ids, ct);
        await InternalReconciliationSettings.WriteAsync(reports, output);
        return reports.Any(r => r.Findings.Any(f => f.Action != InternalAction.Adopted)) ? 2 : 0;
    }
}
