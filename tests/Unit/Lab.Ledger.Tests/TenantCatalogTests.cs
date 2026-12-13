using Lab.Application;
using Lab.CardNetwork;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Lab.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Tests;

public sealed class TenantCatalogTests
{
    private static TenantCatalog Catalog() => new(TenantCatalog.PlatformBaseline, new Dictionary<string, TenantDefinition>
    {
        [TenantCatalog.DefaultTenant] = new(),
        ["uk"] = new() { Settings = new TenantOverrides { Name = "Harbour Bank UK", Currency = "GBP", AllowedCurrencies = ["GBP"] } },
        ["off"] = new() { Settings = new TenantOverrides { Name = "Closed Bank", Currency = "GBP", Disabled = true } },
    });

    private static IEnumerable<Func<Harness, string, string, Task<Error>>> Originations()
    {
        yield return async (h, tenant, ccy) => (await h.Send<FundWalletCommand, Unit>(new(tenant, Guid.NewGuid(), ccy, 10_00, Guid.NewGuid().ToString()))).Error;
        yield return async (h, tenant, ccy) => (await h.Send<OpenDepositCommand, Guid>(new(tenant, Guid.NewGuid(), ccy, 10_00, 30, 100, "acme", Guid.NewGuid().ToString()))).Error;
        yield return async (h, tenant, ccy) => (await h.Send<AuthorizeCardCommand, Guid>(new(tenant, Guid.NewGuid(), ccy, 10_00, "shop", Guid.NewGuid().ToString()))).Error;
        yield return async (h, tenant, ccy) => (await h.Send<RequestPayoutCommand, Guid>(new(tenant, Guid.NewGuid(), ccy, 10_00, "dest", Guid.NewGuid().ToString()))).Error;
    }

    [Theory]
    [InlineData("mars", "GBP", "tenant.unknown", ErrorType.Forbidden)]
    [InlineData("off", "GBP", "tenant.disabled", ErrorType.Forbidden)]
    [InlineData("uk", "USD", "tenant.currency_not_allowed", ErrorType.BusinessRule)]
    public async Task Every_command_that_opens_money_movement_asks_the_catalog_first(string tenant, string currency, string code, ErrorType type)
    {
        var h = new Harness(tenants: Catalog());

        foreach (var send in Originations())
        {
            var error = await send(h, tenant, currency);
            error.Code.ShouldBe(code);
            error.Type.ShouldBe(type);
        }

        (await h.Sp.GetRequiredService<ILedgerQueries>().TrialBalanceAsync(tenant, default)).Balances.ShouldBeEmpty();
        h.Bank.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task A_known_tenant_in_an_allowed_currency_books_as_before()
    {
        var h = new Harness(tenants: Catalog());
        var customer = Guid.NewGuid();

        await h.Fund(customer, 100_00);
        (await h.Send<AuthorizeCardCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 30_00, "shop", Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        (await h.Wallet(customer)).ShouldBe(70_00);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_tenant_without_an_allowed_currency_list_is_not_restricted()
    {
        var h = new Harness(tenants: Catalog());

        (await h.Send<FundWalletCommand, Unit>(new(TenantCatalog.DefaultTenant, Guid.NewGuid(), "GBP", 10_00, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task The_card_network_is_declined_for_a_card_of_a_disabled_tenant()
    {
        var h = new Harness(tenants: Catalog());
        h.Sp.GetRequiredService<ICardDirectory>().ShouldBeOfType<InMemoryCardDirectory>().Register("tok_off", new CardHolder("off", Guid.NewGuid()));
        var processor = h.Sp.GetRequiredService<CardNetworkProcessor>();

        var outcome = await processor.ApplyAsync(new NetworkAuthorization("net-1", "tok_off", 10_00, "GBP", "shop"), default);

        outcome.ShouldBe(NetworkOutcome.Declined);
        (await h.Sp.GetRequiredService<ILedgerQueries>().TrialBalanceAsync("off", default)).Balances.ShouldBeEmpty();
    }
}
