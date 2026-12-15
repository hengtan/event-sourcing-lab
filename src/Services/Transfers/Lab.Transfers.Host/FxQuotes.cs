using Lab.Auth;
using Lab.Providers.Fx;
using Lab.Transfers.Contracts;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Transfers.Host;

public sealed record FxProviderSettings(string Name, int LatencyMs, int SpreadBps, FakeFxBehavior Behavior);

public sealed record FxSettings(TimeSpan PerProviderTimeout, IReadOnlyList<FxProviderSettings> Providers)
{
    public static readonly IReadOnlyList<FxProviderSettings> DefaultProviders =
    [
        new("alpha", 80, 40, FakeFxBehavior.Answer),
        new("bravo", 150, 25, FakeFxBehavior.Answer),
        new("charlie", 250, 10, FakeFxBehavior.Answer),
    ];

    public static FxSettings From(IConfiguration configuration)
    {
        var timeout = configuration.GetValue("Fx:PerProviderTimeoutMs", 800);
        var configured = configuration.GetSection("Fx:Providers").GetChildren()
            .Select(p => new FxProviderSettings(
                p["Name"] ?? string.Empty,
                p.GetValue("LatencyMs", 100),
                p.GetValue("SpreadBps", 0),
                p.GetValue("Behavior", FakeFxBehavior.Answer)))
            .ToArray();
        var providers = configured.Length == 0 ? DefaultProviders : configured;
        if (timeout < 1 || providers.Any(p => string.IsNullOrWhiteSpace(p.Name) || p.LatencyMs < 0 || p.SpreadBps is < 0 or >= 10_000)
            || providers.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != providers.Count)
        {
            throw new InvalidOperationException("Fx needs PerProviderTimeoutMs >= 1 and providers with a unique Name, LatencyMs >= 0 and SpreadBps from 0 to 9999.");
        }

        return new FxSettings(TimeSpan.FromMilliseconds(timeout), providers);
    }
}

/// <summary>
/// Quotes a currency conversion by asking three simulated FX providers at the same time. The providers are fakes with injected latency,
/// because the point is the I/O shape of the call: waiting on three remote answers costs the slowest of them, not their sum.
/// </summary>
public static class FxQuotes
{
    /// <summary>Mid-market rates for the simulated desks, scaled by 1,000,000. Each provider quotes these minus its own spread.</summary>
    public static readonly IReadOnlyDictionary<string, long> MidRatesMicros = new Dictionary<string, long>(StringComparer.Ordinal)
    {
        ["USD/BRL"] = 5_430_000,
        ["BRL/USD"] = 184_162,
        ["EUR/BRL"] = 5_890_000,
        ["BRL/EUR"] = 169_779,
        ["GBP/BRL"] = 6_880_000,
        ["BRL/GBP"] = 145_349,
        ["USD/EUR"] = 921_900,
        ["EUR/USD"] = 1_084_700,
        ["USD/GBP"] = 789_200,
        ["GBP/USD"] = 1_267_100,
        ["USD/JPY"] = 151_200_000,
        ["JPY/USD"] = 6_614,
    };

    public static IServiceCollection AddFxQuotes(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = FxSettings.From(configuration);
        services.AddSingleton(settings);
        services.AddSingleton(sp =>
        {
            var time = sp.GetRequiredService<TimeProvider>();
            var providers = settings.Providers.Select(p => new FakeFxProvider(
                p.Name, MidRatesMicros.ToDictionary(r => r.Key, r => r.Value * (10_000 - p.SpreadBps) / 10_000, StringComparer.Ordinal),
                TimeSpan.FromMilliseconds(p.LatencyMs), time, p.Behavior));
            return new FxQuoteBroker(providers, settings.PerProviderTimeout, time);
        });
        return services;
    }

    public static void MapFxQuotes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/fx/quotes", async (string? from, string? to, long? amountMinor, FxQuoteBroker broker, CancellationToken ct) =>
        {
            var result = await broker.QuoteAsync(from?.Trim().ToUpperInvariant(), to?.Trim().ToUpperInvariant(), amountMinor ?? 0, ct);
            return result.IsFailure ? result.Error.ToProblem() : Results.Ok(ToResponse(result.Value));
        })
            .RequireCustomer()
            .Produces<FxQuoteResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithName("quoteFx");
    }

    private static FxQuoteResponse ToResponse(BestFxQuote quote) => new(
        quote.From, quote.To, quote.AmountMinor, quote.ConvertedMinor, quote.Best.RateMicros, quote.Best.Provider, quote.Best.QuotedAt,
        (long)quote.Elapsed.TotalMilliseconds,
        quote.Outcomes.Select(o => new FxProviderOutcomeResponse(o.Provider, StatusName(o.Status), o.RateMicros, (long)o.Elapsed.TotalMilliseconds)).ToArray());

    private static string StatusName(FxProviderStatus status) => status switch
    {
        FxProviderStatus.Quoted => "quoted",
        FxProviderStatus.TimedOut => "timed_out",
        FxProviderStatus.NotQuoted => "not_quoted",
        _ => "failed",
    };
}
