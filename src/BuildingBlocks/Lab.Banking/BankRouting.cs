namespace Lab.Banking;

/// <summary>No bank is configured for this tenant. Nothing was sent anywhere: a tenant without a route never borrows another tenant's bank.</summary>
public sealed class BankNotConfiguredException(string tenantId, string message) : Exception(message)
{
    public string TenantId { get; } = tenantId;
}

/// <summary>The bank one tenant talks to: the provider name from configuration and the adapter that speaks that bank's protocol.</summary>
public sealed record BankRoute(string ProviderName, IBankingProvider Provider);

/// <summary>Finds the bank of a tenant. The core asks this and then talks only to the port it gets back.</summary>
public interface IBankingProviderRegistry
{
    /// <summary>The route of the tenant. Throws <see cref="BankNotConfiguredException"/> when the tenant has none.</summary>
    BankRoute For(string tenantId);
}

/// <summary>One bank for every tenant: the single-bank deployment, chosen on purpose by configuring only <c>Bank:BaseUrl</c>.</summary>
public sealed class SingleBankRegistry(IBankingProvider bank, string name = SingleBankRegistry.DefaultName) : IBankingProviderRegistry
{
    public const string DefaultName = "default";

    public BankRoute For(string tenantId) => new(name, bank);
}

/// <summary>
/// Which provider name each tenant uses. Tenant ids compare without case, like the tenant catalog.
/// A tenant that is not in the map fails closed: there is no default route.
/// </summary>
public sealed class BankTenantMap
{
    private readonly Dictionary<string, string> _routes;

    public BankTenantMap(IReadOnlyDictionary<string, string> routes, IReadOnlyCollection<string> providers)
    {
        var known = new HashSet<string>(providers, StringComparer.OrdinalIgnoreCase);
        _routes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (tenant, provider) in routes)
        {
            if (string.IsNullOrWhiteSpace(tenant))
            {
                throw new ArgumentException("A bank route needs a tenant id.", nameof(routes));
            }

            if (string.IsNullOrWhiteSpace(provider) || !known.Contains(provider))
            {
                throw new ArgumentException($"Tenant '{tenant}' is routed to bank provider '{provider}', which is not configured.", nameof(routes));
            }

            _routes[tenant.Trim()] = known.First(p => string.Equals(p, provider.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }

    public IReadOnlyCollection<string> Tenants => [.. _routes.Keys.Order(StringComparer.Ordinal)];

    public string ProviderFor(string tenantId) =>
        !string.IsNullOrWhiteSpace(tenantId) && _routes.TryGetValue(tenantId.Trim(), out var provider)
            ? provider
            : throw new BankNotConfiguredException(tenantId, $"No bank is configured for tenant '{tenantId}'. Add Bank:Tenants:{tenantId} naming one of Bank:Providers.");
}
