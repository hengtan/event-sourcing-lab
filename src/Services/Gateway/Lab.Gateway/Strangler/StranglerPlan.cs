using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Template;

namespace Lab.Gateway.Strangler;

public sealed record RoutePlan(string Method, string Template, TemplateMatcher Matcher);

public sealed record SeamPlan(
    string Name,
    MigrationStage Stage,
    int CanaryPercent,
    IReadOnlySet<string> CanaryTenants,
    bool Rollback,
    IReadOnlyList<RoutePlan> Routes,
    IReadOnlySet<string> IgnoreFields);

/// <summary>The validated, compiled form of the Strangler section. A plan that fails validation is never served.</summary>
public sealed class StranglerPlan
{
    private StranglerPlan(StranglerOptions options, IReadOnlyList<SeamPlan> seams)
    {
        TenantHeader = options.TenantHeader;
        LegacyCluster = options.LegacyCluster;
        ModernCluster = options.ModernCluster;
        ShadowTimeout = TimeSpan.FromMilliseconds(options.ShadowTimeoutMs);
        MaxCompareBytes = options.MaxCompareBytes;
        Seams = seams;
    }

    public string TenantHeader { get; }

    public string LegacyCluster { get; }

    public string ModernCluster { get; }

    public TimeSpan ShadowTimeout { get; }

    public int MaxCompareBytes { get; }

    public IReadOnlyList<SeamPlan> Seams { get; }

    public static StranglerPlan Compile(StranglerOptions options, out IReadOnlyList<string> errors)
    {
        var problems = new List<string>();
        if (options.ShadowTimeoutMs <= 0)
        {
            problems.Add("ShadowTimeoutMs must be positive.");
        }

        if (options.MaxCompareBytes <= 0)
        {
            problems.Add("MaxCompareBytes must be positive.");
        }

        if (string.IsNullOrWhiteSpace(options.TenantHeader))
        {
            problems.Add("TenantHeader is required.");
        }

        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seams = new List<SeamPlan>();
        foreach (var (name, seam) in options.Seams.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            if (!Enum.IsDefined(seam.Stage))
            {
                problems.Add($"Seam {name}: Stage must be Legacy, Shadow, Canary, Cutover or Retired.");
            }

            if (seam.CanaryPercent is < 0 or > 100)
            {
                problems.Add($"Seam {name}: CanaryPercent must be between 0 and 100.");
            }

            if (seam.Rollback && seam.Stage == MigrationStage.Retired)
            {
                problems.Add($"Seam {name} is retired, so there is no legacy route to roll back to.");
            }

            if (seam.Routes.Count == 0)
            {
                problems.Add($"Seam {name} has no routes.");
            }

            var routes = new List<RoutePlan>();
            foreach (var spec in seam.Routes)
            {
                if (Parse(spec) is not { } route)
                {
                    problems.Add($"Seam {name}: route '{spec}' is not 'METHOD /template'.");
                    continue;
                }

                var signature = $"{route.Method} {route.Template}";
                if (seen.TryGetValue(signature, out var owner))
                {
                    problems.Add($"Route '{signature}' is in seams {owner} and {name}; a route belongs to one seam.");
                    continue;
                }

                seen[signature] = name;
                routes.Add(route);
            }

            seams.Add(new SeamPlan(name, seam.Stage, seam.CanaryPercent, seam.CanaryTenants.ToHashSet(StringComparer.Ordinal), seam.Rollback, routes,
                seam.IgnoreFields.ToHashSet(StringComparer.Ordinal)));
        }

        errors = problems;
        return new StranglerPlan(options, seams);
    }

    /// <summary>
    /// Checks a reload against the plan in force. A retired seam stays retired: the monolith stopped receiving its writes when
    /// write-back was turned off, so sending its routes anywhere else, by a new stage or by dropping the seam, would serve stale data.
    /// </summary>
    public static IReadOnlyList<string> TransitionErrors(StranglerPlan current, StranglerPlan next)
    {
        var problems = new List<string>();
        foreach (var retired in current.Seams.Where(s => s.Stage == MigrationStage.Retired))
        {
            var successor = next.Seams.FirstOrDefault(s => string.Equals(s.Name, retired.Name, StringComparison.Ordinal));
            if (successor is null)
            {
                problems.Add($"Seam {retired.Name} is retired and cannot be removed from the plan.");
            }
            else if (successor.Stage != MigrationStage.Retired)
            {
                problems.Add($"Seam {retired.Name} is retired and cannot move back to {successor.Stage}.");
            }
            else if (retired.Routes.Any(r => !successor.Routes.Any(n => n.Method == r.Method && n.Template == r.Template)))
            {
                problems.Add($"Seam {retired.Name} is retired and cannot release its routes.");
            }
        }

        return problems;
    }

    public bool TryMatch(string method, PathString path, out SeamPlan seam, out RoutePlan route)
    {
        if (HttpMethods.IsHead(method))
        {
            method = HttpMethods.Get;
        }

        foreach (var candidate in Seams)
        {
            foreach (var r in candidate.Routes)
            {
                if (string.Equals(r.Method, method, StringComparison.OrdinalIgnoreCase) && r.Matcher.TryMatch(path, new RouteValueDictionary()))
                {
                    seam = candidate;
                    route = r;
                    return true;
                }
            }
        }

        seam = null!;
        route = null!;
        return false;
    }

    private static RoutePlan? Parse(string spec)
    {
        var parts = spec.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !parts[1].StartsWith('/') || !parts[0].All(char.IsAsciiLetter))
        {
            return null;
        }

        try
        {
            var template = TemplateParser.Parse(parts[1]);
            return new RoutePlan(parts[0].ToUpperInvariant(), parts[1], new TemplateMatcher(template, new RouteValueDictionary()));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
