using System.Reflection;
using System.Text.RegularExpressions;

namespace Lab.ArchitectureTests;

/// <summary>
/// The PCI scope as a property of the compiled code (docs/ESCOPO-PCI.md): no event, command, contract, message, entity or option of any
/// Lab assembly has a field, property or constructor parameter named after a card number, a security code or track data. The names
/// follow scripts/pci-scope.py, which applies the same rule to the published contracts.
/// </summary>
public partial class CardDataRules
{
    private static readonly HashSet<string> Forbidden =
    [
        "pan", "cardpan", "cardno", "cardnumber", "primaryaccountnumber",
        "cvv", "cvv2", "cvc", "cvc2", "cvn", "cardverificationvalue", "cardverificationcode", "securitycode", "cardsecuritycode",
        "track1", "track2", "trackdata", "magstripe", "magneticstripe", "pinblock",
    ];

    private static readonly string[] ForbiddenSuffixes = ["cardnumber", "cvv", "cvv2", "cvc", "cvc2", "securitycode", "trackdata", "pinblock"];

    [GeneratedRegex("[^a-z0-9]")]
    private static partial Regex NotAlphanumeric();

    [GeneratedRegex("^<(?<name>.+)>k__BackingField$")]
    private static partial Regex BackingField();

    public static bool IsCardDataName(string name)
    {
        var backing = BackingField().Match(name);
        var normalized = NotAlphanumeric().Replace((backing.Success ? backing.Groups["name"].Value : name).ToLowerInvariant(), string.Empty);
        return Forbidden.Contains(normalized) || ForbiddenSuffixes.Any(normalized.EndsWith);
    }

    internal static IReadOnlyList<Assembly> LabAssemblies() =>
        [.. Directory.GetFiles(AppContext.BaseDirectory, "Lab.*.dll")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => name is not null && !name.EndsWith("Tests", StringComparison.Ordinal) && name != "Lab.TestSupport")
            .Select(name => Assembly.Load(name!))];

    private static IEnumerable<Type> TypesOf(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            return e.Types.OfType<Type>();
        }
    }

    internal static IEnumerable<string> Offenders(IEnumerable<Type> types)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var type in types)
        {
            var names = type.GetProperties(all).Select(p => p.Name)
                .Concat(type.GetFields(all).Select(f => f.Name))
                .Concat(type.GetConstructors(all).SelectMany(c => c.GetParameters()).Select(p => p.Name ?? string.Empty));
            foreach (var name in names.Where(IsCardDataName).Distinct())
            {
                yield return $"{type.FullName}.{name}";
            }
        }
    }

    [Fact]
    public void No_type_of_ours_can_hold_a_card_number_a_security_code_or_track_data()
    {
        var assemblies = LabAssemblies();
        assemblies.Count.ShouldBeGreaterThan(40);
        assemblies.Select(a => a.GetName().Name).ShouldContain("Lab.CardNetwork");

        var offenders = Offenders(assemblies.SelectMany(TypesOf)).ToList();

        offenders.ShouldBeEmpty($"Card data is out of scope, accept a payment token instead: {string.Join(", ", offenders)}");
    }

    private sealed record SeededCheckout(Guid OrderId, string CardNumber, string Cvv);

    private sealed record SeededTrack(string Track2);

    [Fact]
    public void The_rule_catches_a_seeded_card_field_and_leaves_look_alikes_alone()
    {
        Offenders([typeof(SeededCheckout), typeof(SeededTrack)]).ShouldBe(
            [$"{typeof(SeededCheckout).FullName}.CardNumber", $"{typeof(SeededCheckout).FullName}.Cvv", $"{typeof(SeededCheckout).FullName}.<CardNumber>k__BackingField",
             $"{typeof(SeededCheckout).FullName}.<Cvv>k__BackingField", $"{typeof(SeededTrack).FullName}.Track2", $"{typeof(SeededTrack).FullName}.<Track2>k__BackingField"],
            ignoreOrder: true);
        IsCardDataName("Span").ShouldBeFalse();
        IsCardDataName("Company").ShouldBeFalse();
        IsCardDataName("CardToken").ShouldBeFalse();
        IsCardDataName("card_number").ShouldBeTrue();
    }
}
