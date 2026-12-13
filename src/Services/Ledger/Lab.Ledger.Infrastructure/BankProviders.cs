using Lab.Banking;
using Lab.Resilience;
using Microsoft.Extensions.Configuration;

namespace Lab.Ledger.Infrastructure;

public enum BankTopology
{
    Unconfigured,
    OneBank,
    Routed,
}

/// <summary>Everything one bank provider runs with. Each provider gets its own HTTP client, timeout, retry, breaker and bulkhead.</summary>
public sealed record BankProviderSettings(
    string Name,
    string Adapter,
    Uri BaseUrl,
    string ApiKey,
    TimeSpan Timeout,
    int RetryAttempts,
    TimeSpan RetryBase,
    int BreakAfter,
    TimeSpan BreakFor,
    int MaxConcurrency,
    IReadOnlyList<string> WebhookSecrets);

/// <summary>
/// Reads the <c>Bank</c> section. Three shapes, and anything in between is refused at startup:
/// nothing (no bank, payouts wait), <c>Bank:BaseUrl</c> alone (one bank for every tenant), or
/// <c>Bank:Providers:{name}</c> plus <c>Bank:Tenants:{tenant}={name}</c> (a bank per tenant, and a tenant without a route has no bank).
/// </summary>
public sealed record BankConfiguration(BankTopology Mode, IReadOnlyList<BankProviderSettings> Providers, BankTenantMap? Tenants)
{
    private static readonly string[] SingleBankKeys = ["BaseUrl", "ApiKey", "WebhookSecret", "WebhookSecretPrevious"];

    public static readonly IReadOnlyCollection<string> Adapters = [HttpBankingProvider.Adapter, PaymentsV2BankingProvider.Adapter];

    public static BankConfiguration Read(IConfiguration configuration, IReadOnlyCollection<string>? knownTenants = null)
    {
        var bank = configuration.GetSection("Bank");
        var providers = bank.GetSection("Providers").GetChildren().ToList();
        var routes = bank.GetSection("Tenants").GetChildren().ToList();
        var problems = new List<string>();

        if (providers.Count == 0)
        {
            if (routes.Count > 0)
            {
                problems.Add("Bank:Tenants is set but Bank:Providers is empty, so the tenants would route to nothing.");
            }

            if (string.IsNullOrWhiteSpace(bank["BaseUrl"]))
            {
                Fail(problems);
                return new BankConfiguration(BankTopology.Unconfigured, [], null);
            }

            var single = Provider(bank, SingleBankRegistry.DefaultName, problems, legacy: true);
            Fail(problems);
            return new BankConfiguration(BankTopology.OneBank, [single!], null);
        }

        foreach (var key in SingleBankKeys.Where(k => !string.IsNullOrWhiteSpace(bank[k])))
        {
            problems.Add($"Bank:{key} is a single-bank setting and cannot be combined with Bank:Providers. Move it under Bank:Providers:{{name}}:{key}.");
        }

        var settings = providers.Select(p => Provider(p, p.Key, problems, legacy: false)).OfType<BankProviderSettings>().ToList();
        var map = routes.ToDictionary(r => r.Key, r => r.Value ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        foreach (var (tenant, provider) in map)
        {
            if (!providers.Any(p => string.Equals(p.Key, provider, StringComparison.OrdinalIgnoreCase)))
            {
                problems.Add($"Bank:Tenants:{tenant} names provider '{provider}', which is not under Bank:Providers.");
            }

            if (knownTenants is not null && !knownTenants.Contains(tenant, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"Bank:Tenants:{tenant} names a tenant that is not in the tenant catalog.");
            }
        }

        Fail(problems);
        return new BankConfiguration(BankTopology.Routed, settings, new BankTenantMap(map, [.. settings.Select(s => s.Name)]));
    }

    private static BankProviderSettings? Provider(IConfigurationSection section, string name, List<string> problems, bool legacy)
    {
        var path = legacy ? "Bank" : $"Bank:Providers:{name}";
        var adapter = legacy ? HttpBankingProvider.Adapter : section["Adapter"] ?? string.Empty;
        if (!Adapters.Contains(adapter, StringComparer.Ordinal))
        {
            problems.Add($"{path}:Adapter is '{adapter}'. Known adapters: {string.Join(", ", Adapters)}.");
        }

        if (!Uri.TryCreate(section["BaseUrl"], UriKind.Absolute, out var baseUrl) || baseUrl.Scheme is not ("http" or "https"))
        {
            problems.Add($"{path}:BaseUrl must be an absolute http or https URL.");
        }

        if (!legacy && string.IsNullOrWhiteSpace(section["ApiKey"]))
        {
            problems.Add($"{path}:ApiKey is required.");
        }

        var settings = new BankProviderSettings(
            name,
            adapter,
            baseUrl ?? new Uri("http://invalid"),
            section["ApiKey"] ?? string.Empty,
            TimeSpan.FromSeconds(Positive(section, "TimeoutSeconds", 10, path, problems)),
            Positive(section, "RetryAttempts", 4, path, problems),
            TimeSpan.FromMilliseconds(Positive(section, "RetryBaseMs", 200, path, problems)),
            Positive(section, "BreakAfter", 5, path, problems),
            TimeSpan.FromSeconds(Positive(section, "BreakSeconds", 30, path, problems)),
            Positive(section, "MaxConcurrency", 64, path, problems),
            [.. new[] { section["WebhookSecret"], section["WebhookSecretPrevious"] }.Where(s => !string.IsNullOrEmpty(s)).Select(s => s!)]);
        return problems.Count == 0 ? settings : null;
    }

    private static int Positive(IConfigurationSection section, string key, int fallback, string path, List<string> problems)
    {
        var raw = section[key];
        if (raw is null)
        {
            return fallback;
        }

        if (int.TryParse(raw, out var value) && value > 0)
        {
            return value;
        }

        problems.Add($"{path}:{key} must be a positive whole number.");
        return fallback;
    }

    private static void Fail(List<string> problems)
    {
        if (problems.Count > 0)
        {
            throw new InvalidOperationException("The bank configuration is not valid: " + string.Join(" ", problems));
        }
    }
}

/// <summary>The pipeline and bulkhead of one provider. They live as long as the process, so a breaker remembers its failures between calls.</summary>
public sealed class BankProviderRuntime(BankProviderSettings settings, TimeProvider time)
{
    public BankProviderSettings Settings { get; } = settings;

    public string ClientName { get; } = BankRegistry.ClientName(settings.Name);

    public CircuitBreaker Breaker { get; } = new($"bank:{settings.Name}", settings.BreakAfter, settings.BreakFor, time);

    public BankBulkhead Bulkhead { get; } = new(settings.Name, settings.MaxConcurrency);

    public ResiliencePipeline Pipeline => new(new RetryPolicy(new RetryOptions(Settings.RetryAttempts, Settings.RetryBase)), Breaker, BankHttp.IsTransient);

    public IBankingProvider Create(HttpClient client) => new BulkheadBankingProvider(
        Settings.Adapter switch
        {
            PaymentsV2BankingProvider.Adapter => new PaymentsV2BankingProvider(client, Pipeline),
            _ => new HttpBankingProvider(client, Pipeline),
        },
        Bulkhead);
}

/// <summary>A bank per tenant. The route is looked up on every call; an HTTP client comes from the factory each time, so handlers rotate as usual.</summary>
public sealed class BankRegistry(BankTenantMap tenants, IReadOnlyDictionary<string, BankProviderRuntime> providers, IHttpClientFactory clients)
    : IBankingProviderRegistry
{
    public static string ClientName(string provider) => $"bank:{provider}";

    public IReadOnlyDictionary<string, BankProviderRuntime> Providers => providers;

    public BankRoute For(string tenantId)
    {
        var name = tenants.ProviderFor(tenantId);
        var runtime = providers[name];
        return new BankRoute(name, runtime.Create(clients.CreateClient(runtime.ClientName)));
    }
}
