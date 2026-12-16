using System.Reflection;
using System.Text.RegularExpressions;
using Lab.Ledger.Application;
using Lab.Ledger.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.ArchitectureTests;

/// <summary>
/// The ledger's <see cref="IFaultPoint"/> can stop a money command for good, so only a test may ever supply one that does anything. These
/// rules read every production assembly this project builds against and the composition the Ledger host uses.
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

    [GeneratedRegex("""<ProjectReference\s+Include="[^"]*\\(Lab\.Ledger\.[A-Za-z]+)\.csproj""", RegexOptions.CultureInvariant)]
    private static partial Regex LedgerReference();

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
        var unseen = ProductionProjects()
            .Where(p => LedgerReference().IsMatch(File.ReadAllText(p).Replace('/', '\\')))
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => !File.Exists(Path.Combine(AppContext.BaseDirectory, name + ".dll")))
            .ToList();

        unseen.ShouldBeEmpty("these projects reference the ledger but are not referenced by Lab.ArchitectureTests, so a fault point in them would go unseen");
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
