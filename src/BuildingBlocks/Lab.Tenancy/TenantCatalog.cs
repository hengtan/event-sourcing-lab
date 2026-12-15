using Lab.SharedKernel;
using Microsoft.Extensions.Configuration;

namespace Lab.Tenancy;

/// <summary>
/// Resolves configuration in layers: the platform baseline, then the tenant, then the product inside that tenant.
/// The first layer that sets a field wins from the bottom up, so a tenant only writes what differs.
/// </summary>
public sealed class TenantCatalog
{
    public const string DefaultTenant = "default";

    private readonly TenantSettings _platform;
    private readonly IReadOnlyDictionary<string, TenantDefinition> _tenants;
    private readonly Dictionary<string, TimeZoneInfo> _zones;
    private readonly TimeZoneInfo _platformZone;

    /// <summary>Fails at startup when a tenant names a time zone this host does not know, instead of bucketing its data in the wrong one later.</summary>
    public TenantCatalog(TenantSettings platform, IReadOnlyDictionary<string, TenantDefinition> tenants)
    {
        _platform = platform;
        _tenants = new Dictionary<string, TenantDefinition>(tenants, StringComparer.OrdinalIgnoreCase);
        _platformZone = ResolveTimeZone(platform.TimeZone, platform.Id);
        _zones = _tenants.Keys.ToDictionary(id => id, id => ResolveTimeZone(Find(id)!.TimeZone, id), StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyCollection<string> Ids => [.. _tenants.Keys.Order(StringComparer.Ordinal)];

    public TenantSettings? Find(string? tenantId, string? product = null)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || !_tenants.TryGetValue(tenantId, out var definition))
        {
            return null;
        }

        var settings = definition.Settings.Apply(_platform with { Id = tenantId.ToLowerInvariant() });
        return product is not null && definition.Products.TryGetValue(product, out var layer) ? layer.Apply(settings) : settings;
    }

    /// <summary>
    /// The zone a tenant's calendar runs in, so a day or a week means what it means to the bank, daylight saving included. An unknown
    /// tenant falls back to the platform baseline, the same way its currency does.
    /// </summary>
    public TimeZoneInfo TimeZoneOf(string? tenantId) =>
        !string.IsNullOrWhiteSpace(tenantId) && _zones.TryGetValue(tenantId, out var zone) ? zone : _platformZone;

    /// <summary>Takes an IANA id such as America/Sao_Paulo, which every supported host resolves through its time zone database.</summary>
    public static TimeZoneInfo ResolveTimeZone(string? id, string tenantId)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id.Trim());
            }
            catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new InvalidOperationException($"Tenant '{tenantId}' sets the time zone '{id}', which this host does not know. Use an IANA id such as America/Sao_Paulo.", e);
            }
        }

        throw new InvalidOperationException($"Tenant '{tenantId}' has no time zone. Use an IANA id such as America/Sao_Paulo.");
    }

    /// <summary>
    /// Admits a tenant for a read or a write, failing closed: an unknown tenant and a disabled tenant are refused with 403,
    /// and when a currency is given it must be one the tenant may book in (422).
    /// </summary>
    public Result<TenantSettings> Admit(string? tenantId, string? currency = null)
    {
        if (Find(tenantId) is not { } tenant)
        {
            return TenantErrors.Unknown;
        }

        if (tenant.Disabled)
        {
            return TenantErrors.Disabled;
        }

        return currency is not null && !tenant.AllowsCurrency(currency)
            ? Error.BusinessRule(TenantErrors.CurrencyNotAllowedCode, $"{tenant.Name} does not book in {currency.ToUpperInvariant()}.")
            : tenant;
    }

    public static TenantSettings PlatformBaseline { get; } = new(DefaultTenant, "Platform", "BRL", "America/Sao_Paulo", "pt-BR", 1_000_000m, false);

    public static TenantCatalog Demo() => new(
        PlatformBaseline,
        new Dictionary<string, TenantDefinition>
        {
            [DefaultTenant] = new(),
            ["uk"] = new()
            {
                Settings = new TenantOverrides { Name = "Harbour Bank UK", Currency = "GBP", TimeZone = "Europe/London", Locale = "en-GB", MaxOperation = 25_000m, KycRequired = true, AllowedCurrencies = ["GBP"] },
                Products = { ["cards"] = new TenantOverrides { MaxOperation = 2_000m } },
            },
            ["us"] = new()
            {
                Settings = new TenantOverrides { Name = "Liberty Trust US", Currency = "USD", TimeZone = "America/New_York", Locale = "en-US", MaxOperation = 50_000m, KycRequired = true, AllowedCurrencies = ["USD"] },
                Products = { ["cards"] = new TenantOverrides { MaxOperation = 5_000m } },
            },
            ["br"] = new()
            {
                Settings = new TenantOverrides { Name = "Banco Aurora BR", Currency = "BRL", TimeZone = "America/Sao_Paulo", Locale = "pt-BR", MaxOperation = 100_000m, KycRequired = true, AllowedCurrencies = ["BRL"] },
            },
        });

    /// <summary>Reads the "Tenants" section. With nothing configured the demo catalog applies, so a bare run still has tenants to test against.</summary>
    public static TenantCatalog From(IConfiguration configuration)
    {
        var section = configuration.GetSection("Tenants");
        if (!section.GetChildren().Any())
        {
            return Demo();
        }

        var tenants = section.GetChildren().ToDictionary(
            child => child.Key,
            child => child.Get<TenantDefinition>() ?? new TenantDefinition(),
            StringComparer.OrdinalIgnoreCase);
        tenants.TryAdd(DefaultTenant, new TenantDefinition());
        return new TenantCatalog(PlatformBaseline, tenants);
    }
}

public static class TenantErrors
{
    public const string CurrencyNotAllowedCode = "tenant.currency_not_allowed";

    public static readonly Error Unknown = Error.Forbidden("tenant.unknown", "The token carries no known tenant.");
    public static readonly Error Disabled = Error.Forbidden("tenant.disabled", "This tenant is disabled.");
}
