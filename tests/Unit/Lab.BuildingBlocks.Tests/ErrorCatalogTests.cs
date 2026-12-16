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

    private static readonly HashSet<string> LegacyFlat =
    [
        "queue_token_expired", "queue_token_invalid", "rate_limit_unavailable", "rate_limited", "service_saturated", "tenant_quota_exceeded",
        "tenant_quota_unavailable", "transfer_queued",
    ];

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EventSourcingLab.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("EventSourcingLab.sln not found above the test binaries.");
    }

    private static Dictionary<string, int[]> Catalog()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), CatalogPath)));
        return document.RootElement.GetProperty("codes").EnumerateArray().ToDictionary(
            c => c.GetProperty("code").GetString()!,
            c => c.GetProperty("status").EnumerateArray().Select(s => s.GetInt32()).ToArray());
    }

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

    [Fact]
    public void Every_cataloged_code_is_domain_dot_reason_or_one_of_the_frozen_legacy_codes()
    {
        var offending = Catalog().Keys
            .Where(code => code != "http.{status}" && !DomainReason().IsMatch(code) && !LegacyFlat.Contains(code))
            .ToList();

        offending.ShouldBeEmpty();
        Catalog().Keys.Where(code => !code.Contains('.', StringComparison.Ordinal)).ToHashSet().SetEquals(LegacyFlat).ShouldBeTrue();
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
