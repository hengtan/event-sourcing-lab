using System.Text;

namespace Lab.Gateway.Strangler;

public enum Target
{
    Legacy,
    Modern,
}

public readonly record struct Decision(Target Primary, bool Shadow);

/// <summary>
/// Decides, per request, which side answers and whether the other side gets a shadow copy. Only safe methods are ever shadowed,
/// because mirroring a write would move money twice. The canary is chosen per tenant and is sticky, so a tenant's reads and writes
/// land on the same side.
/// </summary>
public static class StranglerRouter
{
    public static Decision Decide(SeamPlan seam, string? tenant, bool safeMethod)
    {
        if (seam.Rollback)
        {
            return new Decision(Target.Legacy, false);
        }

        return seam.Stage switch
        {
            MigrationStage.Legacy => new Decision(Target.Legacy, false),
            MigrationStage.Shadow => new Decision(Target.Legacy, safeMethod),
            MigrationStage.Canary => new Decision(InCanary(seam, tenant) ? Target.Modern : Target.Legacy, safeMethod),
            MigrationStage.Cutover => new Decision(Target.Modern, safeMethod),
            MigrationStage.Retired => new Decision(Target.Modern, false),
            _ => new Decision(Target.Legacy, false),
        };
    }

    public static bool InCanary(SeamPlan seam, string? tenant)
    {
        if (string.IsNullOrEmpty(tenant))
        {
            return false;
        }

        return seam.CanaryTenants.Contains(tenant) || Bucket(tenant) < seam.CanaryPercent;
    }

    /// <summary>FNV-1a of the tenant id, folded into 0 to 99. The same tenant always lands in the same bucket, on every gateway.</summary>
    public static int Bucket(string tenant)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(tenant))
        {
            hash = unchecked((hash ^ b) * 16777619u);
        }

        return (int)(hash % 100);
    }
}
