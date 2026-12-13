using System.Net;
using System.Net.Http.Json;
using Lab.Auth;
using Lab.Identity.Contracts;

namespace Lab.Identity.IntegrationTests;

public sealed class TenantSettingsAccessTests
{
    private static string Token(string role, string? tenant) =>
        new TokenIssuer(new AuthSettings(Harness.SigningKey), TimeProvider.System).Issue("staff-1", role, TimeSpan.FromMinutes(5), tenant).Value;

    private static async Task<HttpResponseMessage> SettingsAsync(HttpClient client, string tenant, string token) =>
        await client.SendAsync(Harness.Authed(HttpMethod.Get, $"/tenants/{tenant}/settings", token));

    [Fact]
    public async Task An_operator_reads_the_settings_of_its_own_tenant_only()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var ukOperator = Token(LabRoles.Operator, "uk");

        var own = await SettingsAsync(client, "uk", ukOperator);
        var other = await SettingsAsync(client, "us", ukOperator);

        own.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await own.Content.ReadFromJsonAsync<TenantSettingsResponse>())!.Currency.ShouldBe("GBP");
        other.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        other.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        (await other.Content.ReadAsStringAsync()).ShouldContain("tenant.not_found");
        (await SettingsAsync(client, "us", Token(LabRoles.Admin, "uk"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_platform_admin_without_a_tenant_reads_any_tenant_and_a_customer_none()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();

        (await SettingsAsync(client, "us", Token(LabRoles.Admin, null))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SettingsAsync(client, "br", Token(LabRoles.Admin, null))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SettingsAsync(client, "mars", Token(LabRoles.Admin, null))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SettingsAsync(client, "uk", Token(LabRoles.Customer, "uk"))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }
}
