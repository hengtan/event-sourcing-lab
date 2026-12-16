using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lab.SharedKernel;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.BuildingBlocks.Tests;

/// <summary>
/// Cross-checks the generated error catalog (contracts/errors/catalog.json, written by scripts/error-catalog.py from the sources) against
/// what the compiled building blocks say, so the text scanner and the code cannot drift apart, and proves the published contract points
/// at the catalog. See docs/CODIGOS-DE-ERRO.md.
/// </summary>
public sealed partial class ErrorCatalogTests
{
    private const string CatalogPath = "contracts/errors/catalog.json";

    [GeneratedRegex("^[a-z][a-z0-9_]*(\\.[a-z0-9_]+)+$")]
    private static partial Regex DomainReason();

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EventSourcingLab.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("EventSourcingLab.sln not found above the test binaries.");
    }

    private sealed record CatalogEntry(int[] Status, bool Legacy, bool Template);

    private static bool Flag(JsonElement entry, string name) => entry.TryGetProperty(name, out var value) && value.GetBoolean();

    private static Dictionary<string, CatalogEntry> Entries()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), CatalogPath)));
        return document.RootElement.GetProperty("codes").EnumerateArray().ToDictionary(
            c => c.GetProperty("code").GetString()!,
            c => new CatalogEntry(c.GetProperty("status").EnumerateArray().Select(s => s.GetInt32()).ToArray(), Flag(c, "legacy"), Flag(c, "template")));
    }

    private static Dictionary<string, int[]> Catalog() => Entries().ToDictionary(e => e.Key, e => e.Value.Status);

    private static IEnumerable<(string Owner, string Name, string Value)> CodeConstants(params Assembly[] assemblies) =>
        from type in assemblies.SelectMany(a => a.GetTypes())
        from fieldInfo in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)
        where fieldInfo.IsLiteral && fieldInfo.FieldType == typeof(string) && (fieldInfo.Name == "Code" || fieldInfo.Name.EndsWith("Code", StringComparison.Ordinal))
        let value = (string)fieldInfo.GetRawConstantValue()!
        where value.Contains('.', StringComparison.Ordinal) || value.Contains('_', StringComparison.Ordinal)
        select (type.Name, fieldInfo.Name, value);

    [Fact]
    public void Every_code_constant_of_the_shared_building_blocks_is_in_the_catalog()
    {
        var catalog = Catalog();
        var constants = CodeConstants(typeof(FrameworkProblems).Assembly, typeof(Error).Assembly).ToList();

        constants.Count.ShouldBeGreaterThan(15);
        foreach (var (owner, name, value) in constants)
        {
            catalog.ShouldContainKey(value, $"{owner}.{name} = \"{value}\" is answered by the code but is not in {CatalogPath}; run make error-catalog");
        }
    }

    [Theory]
    [InlineData(StatusCodes.Status400BadRequest)]
    [InlineData(StatusCodes.Status401Unauthorized)]
    [InlineData(StatusCodes.Status403Forbidden)]
    [InlineData(StatusCodes.Status404NotFound)]
    [InlineData(StatusCodes.Status405MethodNotAllowed)]
    [InlineData(StatusCodes.Status406NotAcceptable)]
    [InlineData(StatusCodes.Status411LengthRequired)]
    [InlineData(StatusCodes.Status413PayloadTooLarge)]
    [InlineData(StatusCodes.Status415UnsupportedMediaType)]
    [InlineData(StatusCodes.Status431RequestHeaderFieldsTooLarge)]
    [InlineData(StatusCodes.Status500InternalServerError)]
    [InlineData(StatusCodes.Status503ServiceUnavailable)]
    public void Every_framework_code_is_cataloged_with_the_status_it_answers(int status)
    {
        var catalog = Catalog();

        catalog.ShouldContainKey(FrameworkProblems.CodeFor(status));
        catalog[FrameworkProblems.CodeFor(status)].ShouldContain(status);
    }

    /// <summary>
    /// The frozen list of flat codes lives only in scripts/error-catalog.py (LEGACY_FLAT), which flags each one as legacy in the catalog.
    /// This test holds the generated catalog to that flag instead of keeping a second copy of the list.
    /// </summary>
    [Fact]
    public void Every_cataloged_code_is_domain_dot_reason_or_flagged_as_frozen_legacy_or_template()
    {
        var entries = Entries();
        var offending = entries.Where(e => !e.Value.Legacy && !e.Value.Template && !DomainReason().IsMatch(e.Key)).Select(e => e.Key).ToList();

        offending.ShouldBeEmpty();
        entries.Where(e => e.Value.Legacy).Select(e => e.Key).ShouldAllBe(code => !code.Contains('.', StringComparison.Ordinal));
        entries.Where(e => e.Value.Legacy).Count().ShouldBeGreaterThan(0);
        entries.Where(e => e.Value.Template).Select(e => e.Key).ShouldBe(["http.{status}"]);
    }

    [Fact]
    public async Task The_published_contract_says_title_is_the_stable_code_and_points_at_the_catalog()
    {
        var app = ServiceHost.Build(["--environment=Production"], (_, _) => { }, a =>
                a.MapGet("/own-problem", () => Error.NotFound("probe.not_found", "No probe here.").ToProblem()).AllowAnonymous(),
            new HostOverrides(
                Config: new Dictionary<string, string?> { ["Auth:SigningKey"] = new string('k', 64) },
                WebHost: w => w.UseUrls("http://127.0.0.1:0")));
        await using (app)
        {
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            using var contract = JsonDocument.Parse(await client.GetStringAsync(new Uri("/openapi/v1.json", UriKind.Relative)));
            await app.StopAsync();

            var title = contract.RootElement.GetProperty("paths").GetProperty("/own-problem").GetProperty("get").GetProperty("responses")
                .GetProperty("default").GetProperty("content").GetProperty("application/problem+json").GetProperty("schema")
                .GetProperty("properties").GetProperty("title").GetProperty("description").GetString();

            title.ShouldNotBeNull().ShouldStartWith("Stable, machine-readable error code.");
            title.ShouldContain(CatalogPath);
        }
    }
}
