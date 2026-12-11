using System.Net;
using System.Net.Http.Headers;
using Lab.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lab.Identity.IntegrationTests;

public sealed class KeycloakStaffTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public KeycloakStaffTests(WebApplicationFactory<Program> factory) =>
        _factory = factory.WithWebHostBuilder(b => b
            .UseSetting("Auth:SigningKey", new string('i', 48))
            .UseSetting("Auth:Authority", "http://localhost:8180/realms/lab")
            .UseSetting("Auth:Audience", "lab")
            .UseSetting("Auth:RequireHttpsMetadata", "false")
            .UseSetting("Email:Provider", "fake"));

    private async Task<HttpStatusCode> SettingsAsync(string? username)
    {
        using var client = _factory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Get, "/tenants/uk/settings");
        if (username is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await RequiresKeycloakFactAttribute.TokenAsync(username));
        }

        return (await client.SendAsync(request)).StatusCode;
    }

    [RequiresKeycloakFact]
    public async Task Tenant_settings_are_staff_only_with_keycloak_roles()
    {
        (await SettingsAsync(null)).ShouldBe(HttpStatusCode.Unauthorized);
        (await SettingsAsync("ana-uk")).ShouldBe(HttpStatusCode.Forbidden);
        (await SettingsAsync("ops-uk")).ShouldBe(HttpStatusCode.OK);
        (await SettingsAsync("admin")).ShouldBe(HttpStatusCode.OK);
    }
}
