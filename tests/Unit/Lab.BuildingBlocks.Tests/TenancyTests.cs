using System.Net.Http.Headers;
using Lab.Auth;
using Lab.SharedKernel;
using Lab.Tenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Lab.BuildingBlocks.Tests;

public sealed class TenancyTests
{
    private static readonly AuthSettings Settings = new(new string('t', 48));

    [Fact]
    public void A_product_layer_overrides_only_what_it_sets_and_inherits_the_rest_from_the_tenant()
    {
        var catalog = TenantCatalog.Demo();

        var bank = catalog.Find("uk")!;
        var cards = catalog.Find("uk", "cards")!;

        bank.MaxOperation.ShouldBe(25_000m);
        cards.MaxOperation.ShouldBe(2_000m);
        cards.Currency.ShouldBe("GBP");
        cards.TimeZone.ShouldBe("Europe/London");
        cards.KycRequired.ShouldBeTrue();
    }

    [Fact]
    public void A_tenant_inherits_the_platform_baseline_for_everything_it_leaves_out()
    {
        var plain = TenantCatalog.Demo().Find("default")!;

        plain.Currency.ShouldBe(TenantCatalog.PlatformBaseline.Currency);
        plain.Locale.ShouldBe(TenantCatalog.PlatformBaseline.Locale);
        plain.MaxOperation.ShouldBe(TenantCatalog.PlatformBaseline.MaxOperation);
    }

    [Fact]
    public void An_unknown_or_empty_tenant_resolves_to_nothing_and_lookup_ignores_case()
    {
        var catalog = TenantCatalog.Demo();

        catalog.Find("mars").ShouldBeNull();
        catalog.Find("").ShouldBeNull();
        catalog.Find(null).ShouldBeNull();
        catalog.Find("UK")!.Id.ShouldBe("uk");
    }

    [Fact]
    public void The_three_demo_banks_each_run_in_their_own_currency_and_time_zone()
    {
        var catalog = TenantCatalog.Demo();

        catalog.Find("uk")!.Currency.ShouldBe("GBP");
        catalog.Find("us")!.Currency.ShouldBe("USD");
        catalog.Find("br")!.Currency.ShouldBe("BRL");
        catalog.Find("us")!.TimeZone.ShouldBe("America/New_York");
    }

    [Fact]
    public void Configuration_replaces_the_demo_catalog_and_still_always_has_the_default_tenant()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tenants:de:Settings:Name"] = "Nordlicht Bank",
            ["Tenants:de:Settings:Currency"] = "eur",
            ["Tenants:de:Settings:Locale"] = "de-DE",
            ["Tenants:de:Products:cards:MaxOperation"] = "1500",
        }).Build();

        var catalog = TenantCatalog.From(configuration);

        catalog.Find("de")!.Currency.ShouldBe("EUR");
        catalog.Find("de", "cards")!.MaxOperation.ShouldBe(1_500m);
        catalog.Find("de")!.MaxOperation.ShouldBe(TenantCatalog.PlatformBaseline.MaxOperation);
        catalog.Find("uk").ShouldBeNull();
        catalog.Find("default").ShouldNotBeNull();
    }

    [Fact]
    public void Every_tenant_resolves_its_own_time_zone_and_an_unknown_tenant_falls_back_to_the_platform()
    {
        var catalog = TenantCatalog.Demo();

        catalog.TimeZoneOf("uk").Id.ShouldBe("Europe/London");
        catalog.TimeZoneOf("US").Id.ShouldBe("America/New_York");
        catalog.TimeZoneOf("br").Id.ShouldBe("America/Sao_Paulo");
        catalog.TimeZoneOf("default").Id.ShouldBe(TenantCatalog.PlatformBaseline.TimeZone);
        catalog.TimeZoneOf("mars").Id.ShouldBe(TenantCatalog.PlatformBaseline.TimeZone);
        catalog.TimeZoneOf(null).Id.ShouldBe(TenantCatalog.PlatformBaseline.TimeZone);
    }

    [Fact]
    public void A_configured_time_zone_wins_over_the_platform_one()
    {
        var catalog = TenantCatalog.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tenants:de:Settings:TimeZone"] = "Europe/Berlin",
            ["Tenants:jp:Settings:Name"] = "Sakura",
        }).Build());

        catalog.TimeZoneOf("de").Id.ShouldBe("Europe/Berlin");
        catalog.TimeZoneOf("jp").Id.ShouldBe(TenantCatalog.PlatformBaseline.TimeZone);
    }

    [Theory]
    [InlineData("Mars/Olympus_Mons")]
    [InlineData("   ")]
    public void A_time_zone_the_host_does_not_know_stops_the_catalog_from_loading(string zone)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tenants:de:Settings:TimeZone"] = zone,
        }).Build();

        var error = Should.Throw<InvalidOperationException>(() => TenantCatalog.From(configuration));

        error.Message.ShouldContain("'de'");
    }

    [Fact]
    public void Admission_fails_closed_for_an_unknown_or_disabled_tenant_and_for_a_currency_outside_the_list()
    {
        var catalog = TenantCatalog.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tenants:de:Settings:Name"] = "Nordlicht Bank",
            ["Tenants:de:Settings:Currency"] = "EUR",
            ["Tenants:de:Settings:AllowedCurrencies:0"] = "eur",
            ["Tenants:de:Settings:AllowedCurrencies:1"] = "CHF",
            ["Tenants:old:Settings:Disabled"] = "true",
        }).Build());

        catalog.Admit("mars").Error.ShouldBe(TenantErrors.Unknown);
        catalog.Admit(null).Error.ShouldBe(TenantErrors.Unknown);
        catalog.Admit("old").Error.ShouldBe(TenantErrors.Disabled);
        catalog.Admit("old", "BRL").Error.ShouldBe(TenantErrors.Disabled);
        catalog.Admit("de", "usd").Error.Code.ShouldBe(TenantErrors.CurrencyNotAllowedCode);
        catalog.Admit("de", "usd").Error.Type.ShouldBe(ErrorType.BusinessRule);
        TenantErrors.Unknown.Type.ShouldBe(ErrorType.Forbidden);
        TenantErrors.Disabled.Type.ShouldBe(ErrorType.Forbidden);
        catalog.Admit("de", "eur").Value.AllowedCurrencies.ShouldBe(["EUR", "CHF"]);
        catalog.Admit("DE", "CHF").IsSuccess.ShouldBeTrue();
        catalog.Admit("default", "JPY").IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void The_demo_banks_book_only_in_their_home_currency_and_the_platform_tenant_is_unrestricted()
    {
        var catalog = TenantCatalog.Demo();

        catalog.Admit("uk", "GBP").IsSuccess.ShouldBeTrue();
        catalog.Admit("uk", "USD").IsFailure.ShouldBeTrue();
        catalog.Admit("us", "USD").IsSuccess.ShouldBeTrue();
        catalog.Admit("br", "GBP").IsFailure.ShouldBeTrue();
        catalog.Admit("uk", "GBP").Value.Disabled.ShouldBeFalse();
        catalog.Find("default")!.AllowedCurrencies.ShouldBeNull();
    }

    [Fact]
    public void The_tenant_context_flows_to_inner_calls_and_is_restored_when_the_scope_ends()
    {
        TenantContext.Current.ShouldBeNull();

        using (TenantContext.Begin("uk"))
        {
            TenantContext.Current.ShouldBe("uk");
            using (TenantContext.Begin("us"))
            {
                TenantContext.Current.ShouldBe("us");
            }

            TenantContext.Current.ShouldBe("uk");
        }

        TenantContext.Current.ShouldBeNull();
    }

    private sealed class Capture : HttpMessageHandler
    {
        public AuthenticationHeaderValue? Header { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Header = request.Headers.Authorization;
            return Task.FromResult(new HttpResponseMessage());
        }
    }

    private static async Task<JsonWebToken?> ServiceTokenForAsync(string? tenant)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new TokenIssuer(Settings, TimeProvider.System));
        var capture = new Capture();
        using var client = new HttpClient(new ServiceTokenHandler(services.BuildServiceProvider(), "transfers") { InnerHandler = capture });

        using (TenantContext.Begin(tenant))
        {
            await client.GetAsync("http://accounts/ping");
        }

        return capture.Header is { } header ? new JsonWebToken(header.Parameter) : null;
    }

    [Fact]
    public async Task A_service_call_made_for_a_tenant_carries_a_token_bound_to_that_tenant()
    {
        var token = await ServiceTokenForAsync("uk");

        token!.GetClaim(LabClaims.Tenant).Value.ShouldBe("uk");
        token.GetClaim(LabClaims.Role).Value.ShouldBe(LabRoles.Service);
    }

    [Fact]
    public async Task A_service_call_made_for_no_tenant_is_a_platform_token_without_the_claim()
    {
        var token = await ServiceTokenForAsync(null);

        token!.TryGetClaim(LabClaims.Tenant, out _).ShouldBeFalse();
    }

    [Fact]
    public void Platform_service_sees_every_tenant_but_a_tenant_bound_caller_only_its_own()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:SigningKey"] = Settings.SigningKey }).Build();
        System.Security.Claims.ClaimsPrincipal Principal(string role, string? tenant)
        {
            var claims = new List<System.Security.Claims.Claim> { new(LabClaims.Role, role) };
            if (tenant is not null)
            {
                claims.Add(new(LabClaims.Tenant, tenant));
            }

            return new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(claims, "test", LabClaims.Subject, LabClaims.Role));
        }

        Principal(LabRoles.Service, null).TenantAllows(configuration, "uk").ShouldBeTrue();
        Principal(LabRoles.Service, "uk").TenantAllows(configuration, "uk").ShouldBeTrue();
        Principal(LabRoles.Service, "uk").TenantAllows(configuration, "us").ShouldBeFalse();
        Principal(LabRoles.Customer, "us").TenantAllows(configuration, "uk").ShouldBeFalse();
        Principal(LabRoles.Customer, null).TenantAllows(configuration, "uk").ShouldBeFalse();
        Principal(LabRoles.Operator, "uk").TenantAllows(configuration, "us").ShouldBeFalse();
    }
}
