using System.Reflection;
using System.Text.RegularExpressions;
using Lab.Ledger.Application;
using Lab.Ledger.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.ArchitectureTests;

/// <summary>
/// The ledger's <see cref="IFaultPoint"/> can stop a money command for good, so only a test may ever supply one that does anything. These
/// rules read every production assembly that can reach the interface and the registrations the Ledger's application and infrastructure
/// layers make; <c>LedgerApiTests</c> asks the real host the same question.
/// </summary>
public partial class FaultPointRules
{
    private static readonly string Root = FindRoot();

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EventSourcingLab.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("EventSourcingLab.sln was not found above the test output.");
    }

    private static IEnumerable<string> ProductionProjects() =>
        Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.csproj", SearchOption.AllDirectories);

    [GeneratedRegex("""<ProjectReference\s+Include="(?:[^"]*\\)?([A-Za-z0-9.]+)\.csproj""", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectReference();

    private static Dictionary<string, IReadOnlyList<string>> ProductionGraph() =>
        ProductionProjects().ToDictionary(
            p => Path.GetFileNameWithoutExtension(p),
            p => (IReadOnlyList<string>)ProjectReference().Matches(File.ReadAllText(p).Replace('/', '\\')).Select(m => m.Groups[1].Value).ToList());

    /// <summary>
    /// The projects of <paramref name="graph"/> that can compile against <paramref name="target"/>: the target itself and every project
    /// that reaches it through any chain of project references, since MSBuild flows project references transitively by default.
    /// </summary>
    internal static IReadOnlyList<string> ProjectsThatCanSee(string target, IReadOnlyDictionary<string, IReadOnlyList<string>> graph)
    {
        var seeing = new HashSet<string>(StringComparer.Ordinal) { target };
        var pending = new Queue<string>([target]);
        while (pending.TryDequeue(out var reached))
        {
            foreach (var (project, references) in graph)
            {
                if (references.Contains(reached) && seeing.Add(project))
                {
                    pending.Enqueue(project);
                }
            }
        }

        return seeing.Where(graph.ContainsKey).Order(StringComparer.Ordinal).ToList();
    }

    private static IEnumerable<Assembly> ProductionAssemblies() =>
        ProductionProjects()
            .Select(Path.GetFileNameWithoutExtension)
            .Select(name => Path.Combine(AppContext.BaseDirectory, name + ".dll"))
            .Where(File.Exists)
            .Select(path => Assembly.LoadFrom(path));

    private static IEnumerable<Type> TypesOf(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException partial)
        {
            return partial.Types.OfType<Type>();
        }
    }

    [Fact]
    public void Every_production_project_that_can_see_the_ledger_is_checked_by_these_rules()
    {
        var seeing = ProjectsThatCanSee(typeof(IFaultPoint).Assembly.GetName().Name!, ProductionGraph());
        var unseen = seeing.Where(name => !File.Exists(Path.Combine(AppContext.BaseDirectory, name + ".dll"))).ToList();

        seeing.ShouldContain("Lab.Ledger.Api");

        unseen.ShouldBeEmpty("these projects reach the ledger application through their project references but are not referenced by Lab.ArchitectureTests, so a fault point in them would go unseen");
    }

    [Fact]
    public void A_project_that_reaches_the_ledger_only_through_another_project_still_counts_as_seeing_it()
    {
        var graph = new Dictionary<string, IReadOnlyList<string>>
        {
            ["Lab.Ledger.Application"] = ["Lab.Banking"],
            ["Lab.Reports.Core"] = ["Lab.Ledger.Application"],
            ["Lab.Reports.Host"] = ["Lab.Reports.Core", "Lab.Web"],
            ["Lab.Web"] = ["Lab.Banking"],
            ["Lab.Banking"] = [],
            ["Lab.Cycle.A"] = ["Lab.Cycle.B"],
            ["Lab.Cycle.B"] = ["Lab.Cycle.A", "Lab.Reports.Core"],
            ["Lab.Island.A"] = ["Lab.Island.B"],
            ["Lab.Island.B"] = ["Lab.Island.A"],
        };

        ProjectsThatCanSee("Lab.Ledger.Application", graph)
            .ShouldBe(["Lab.Cycle.A", "Lab.Cycle.B", "Lab.Ledger.Application", "Lab.Reports.Core", "Lab.Reports.Host"]);
    }

    [Fact]
    public void No_production_assembly_implements_a_fault_point_other_than_the_no_op()
    {
        var implementations = ProductionAssemblies()
            .SelectMany(TypesOf)
            .Where(t => typeof(IFaultPoint).IsAssignableFrom(t) && t is { IsInterface: false })
            .Select(t => t.FullName)
            .ToList();

        implementations.ShouldBe([typeof(NoFaultPoint).FullName]);
        typeof(NoFaultPoint).IsSealed.ShouldBeTrue();
        typeof(NoFaultPoint).GetConstructors().ShouldBeEmpty();
    }

    [Fact]
    public void The_ledger_composition_resolves_the_no_op_fault_point()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(TimeProvider.System);
        services.AddLedgerApplication();
        services.AddLedgerInfrastructure(configuration);
        using var sp = services.BuildServiceProvider();

        services.Where(d => d.ServiceType == typeof(IFaultPoint)).ShouldHaveSingleItem();
        sp.GetRequiredService<IFaultPoint>().ShouldBeSameAs(NoFaultPoint.Instance);
    }
}
