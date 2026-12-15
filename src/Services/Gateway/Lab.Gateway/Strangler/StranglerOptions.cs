namespace Lab.Gateway.Strangler;

/// <summary>The five stages a seam walks through. Each one is a config value, so moving forward or back needs no deploy.</summary>
public enum MigrationStage
{
    Legacy,
    Shadow,
    Canary,
    Cutover,
    Retired,
}

public sealed class StranglerOptions
{
    public const string Section = "Strangler";

    public string TenantHeader { get; set; } = "X-Tenant-Id";

    public string LegacyCluster { get; set; } = "legacy";

    public string ModernCluster { get; set; } = "modern";

    public int ShadowTimeoutMs { get; set; } = 2000;

    public int MaxCompareBytes { get; set; } = 256 * 1024;

    public IDictionary<string, SeamOptions> Seams { get; } = new Dictionary<string, SeamOptions>(StringComparer.Ordinal);
}

/// <summary>
/// One seam is one bounded context leaving the monolith: every route that reads or writes the data it owns moves together, at the
/// same stage, so a tenant never has its writes on one side and its reads on the other.
/// </summary>
public sealed class SeamOptions
{
    public MigrationStage Stage { get; set; } = MigrationStage.Legacy;

    public int CanaryPercent { get; set; }

    public IList<string> CanaryTenants { get; } = new List<string>();

    public bool Rollback { get; set; }

    public IList<string> Routes { get; } = new List<string>();

    public IList<string> IgnoreFields { get; } = new List<string>();
}
