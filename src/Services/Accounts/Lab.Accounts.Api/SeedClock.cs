using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Lab.Accounts.Api;

public sealed class SeedClockOptions
{
    public const string EnabledKey = "Seed:ClockEnabled";
    public const string DemoKey = "Seed:DemoMode";
    public const string Header = "X-Seed-Clock";

    public static bool Enabled(IConfiguration configuration) => configuration.GetValue(EnabledKey, false);

    public static void Validate(IConfiguration configuration, bool production)
    {
        if (Enabled(configuration) && production && !configuration.GetValue(DemoKey, false))
        {
            throw new InvalidOperationException($"{EnabledKey} would let a caller choose the time of an event. It is refused in Production unless {DemoKey}=true is set on purpose for a public demo seed.");
        }
    }
}

public sealed class SeedTimeProvider : TimeProvider
{
    private static readonly AsyncLocal<DateTimeOffset?> Current = new();

    public static IDisposable Use(DateTimeOffset at)
    {
        Current.Value = at;
        return new Reset();
    }

    public override DateTimeOffset GetUtcNow() => Current.Value ?? base.GetUtcNow();

    private sealed class Reset : IDisposable
    {
        public void Dispose() => Current.Value = null;
    }
}

public sealed record SeedClockDecision(bool Accepted, DateTimeOffset At, string? Reason);

public sealed class SeedClockGate(TimeProvider real)
{
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _last = new();

    public SeedClockDecision Evaluate(string? header, bool forwarded, IPAddress? remote, Guid? account)
    {
        if (forwarded)
        {
            return Reject("the request came through a proxy");
        }

        if (remote is not null && !IsInternal(remote))
        {
            return Reject("the caller is not on the internal network");
        }

        if (!DateTimeOffset.TryParse(header, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
        {
            return Reject("the value is not an ISO 8601 timestamp");
        }

        if (at > real.GetUtcNow())
        {
            return Reject("the time is in the future");
        }

        if (account is { } id && _last.TryGetValue(id, out var last) && at < last)
        {
            return Reject($"the time goes back before {last:O} for this account");
        }

        return new SeedClockDecision(true, at, null);
    }

    public void Record(Guid account, DateTimeOffset at) => _last.AddOrUpdate(account, at, (_, old) => at > old ? at : old);

    private static SeedClockDecision Reject(string reason) => new(false, default, reason);

    private static bool IsInternal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        var b = address.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168));
    }
}

public static partial class SeedClockExtensions
{
    [GeneratedRegex("^/accounts/([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})(/|$)")]
    private static partial Regex AccountPath();

    public static IServiceCollection AddSeedClock(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        SeedClockOptions.Validate(configuration, environment.IsProduction());
        if (!SeedClockOptions.Enabled(configuration))
        {
            return services;
        }

        services.AddSingleton<TimeProvider>(new SeedTimeProvider());
        services.AddSingleton(sp => new SeedClockGate(TimeProvider.System));
        return services;
    }

    public static WebApplication UseSeedClock(this WebApplication app)
    {
        if (!SeedClockOptions.Enabled(app.Configuration))
        {
            return app;
        }

        var gate = app.Services.GetRequiredService<SeedClockGate>();
        app.Use(async (context, next) =>
        {
            if (!context.Request.Headers.TryGetValue(SeedClockOptions.Header, out var value))
            {
                await next();
                return;
            }

            var match = AccountPath().Match(context.Request.Path.Value ?? string.Empty);
            Guid? account = match.Success ? Guid.Parse(match.Groups[1].Value) : null;
            var decision = gate.Evaluate(value.ToString(), context.Request.Headers.ContainsKey("X-Forwarded-For"), context.Connection.RemoteIpAddress, account);
            if (!decision.Accepted)
            {
                await Results.Problem(title: "The seed clock was refused", detail: decision.Reason, statusCode: StatusCodes.Status400BadRequest, extensions: new Dictionary<string, object?> { ["code"] = "seed_clock.rejected" }).ExecuteAsync(context);
                return;
            }

            using (SeedTimeProvider.Use(decision.At))
            {
                await next();
            }

            if (account is { } id && context.Response.StatusCode < 300)
            {
                gate.Record(id, decision.At);
            }
        });
        return app;
    }
}
