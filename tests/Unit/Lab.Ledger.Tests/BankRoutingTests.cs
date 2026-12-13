using System.Net;
using Lab.Banking;
using Lab.EventSourcing;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.Resilience;
using Lab.SharedKernel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Tests;

/// <summary>A registry the test fills by hand: each tenant to a named bank, and nothing else.</summary>
public sealed class MapRegistry(Dictionary<string, BankRoute> routes) : IBankingProviderRegistry
{
    public BankRoute For(string tenantId) =>
        routes.TryGetValue(tenantId, out var route) ? route : throw new BankNotConfiguredException(tenantId, $"No bank for '{tenantId}'.");
}

/// <summary>An HTTP bank that answers what the test says, counts the calls, and can hang until released.</summary>
public sealed class StubBankHandler(HttpStatusCode status) : HttpMessageHandler
{
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _calls;

    public bool Hang { get; set; }

    public int Calls => _calls;

    public void Release() => _release.TrySetResult();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        if (Hang)
        {
            await _release.Task.WaitAsync(cancellationToken);
        }

        var path = request.RequestUri!.AbsolutePath;
        var body = path == "/v2/statement" ? """{"entries":[]}""" : path == "/statement" ? "[]" : """{"transferId":"tr_1","reference":"r","status":"settled","amountMinor":1,"currency":"GBP"}""";
        return new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }
}

public class BankRoutingTests
{
    private static IConfiguration Config(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static Dictionary<string, string?> TwoBanks() => new()
    {
        ["Bank:Providers:bank-a:Adapter"] = "transfers-v1",
        ["Bank:Providers:bank-a:BaseUrl"] = "https://bank-a.test",
        ["Bank:Providers:bank-a:ApiKey"] = "key-a",
        ["Bank:Providers:bank-a:TimeoutSeconds"] = "3",
        ["Bank:Providers:bank-a:BreakAfter"] = "2",
        ["Bank:Providers:bank-a:RetryAttempts"] = "1",
        ["Bank:Providers:bank-a:MaxConcurrency"] = "2",
        ["Bank:Providers:bank-b:Adapter"] = "payments-v2",
        ["Bank:Providers:bank-b:BaseUrl"] = "https://bank-b.test",
        ["Bank:Providers:bank-b:ApiKey"] = "key-b",
        ["Bank:Providers:bank-b:TimeoutSeconds"] = "20",
        ["Bank:Providers:bank-b:BreakAfter"] = "9",
        ["Bank:Tenants:uk"] = "bank-a",
        ["Bank:Tenants:US"] = "BANK-B",
    };

    private static string[] Catalog => ["default", "uk", "us", "br"];

    private static InvalidOperationException Refused(Dictionary<string, string?> values) =>
        Should.Throw<InvalidOperationException>(() => BankConfiguration.Read(Config(values), Catalog));

    [Fact]
    public void The_map_routes_each_tenant_to_its_own_provider_ignoring_case()
    {
        var map = new BankTenantMap(new Dictionary<string, string> { ["uk"] = "bank-a", ["us"] = "BANK-B" }, ["bank-a", "bank-b"]);

        map.ProviderFor("uk").ShouldBe("bank-a");
        map.ProviderFor("UK").ShouldBe("bank-a");
        map.ProviderFor("us").ShouldBe("bank-b");
    }

    [Theory]
    [InlineData("br")]
    [InlineData("")]
    [InlineData("  ")]
    public void A_tenant_without_a_route_fails_closed_and_borrows_no_other_bank(string tenant)
    {
        var map = new BankTenantMap(new Dictionary<string, string> { ["uk"] = "bank-a", ["us"] = "bank-b" }, ["bank-a", "bank-b"]);

        var refused = Should.Throw<BankNotConfiguredException>(() => map.ProviderFor(tenant));

        refused.TenantId.ShouldBe(tenant);
        refused.Message.ShouldContain("No bank is configured");
    }

    [Fact]
    public void A_route_to_an_unknown_provider_is_refused_when_the_map_is_built()
    {
        Should.Throw<ArgumentException>(() => new BankTenantMap(new Dictionary<string, string> { ["uk"] = "bank-z" }, ["bank-a"]))
            .Message.ShouldContain("bank-z");
    }

    [Fact]
    public void Nothing_configured_means_no_bank_and_a_base_url_alone_means_one_bank_for_everyone()
    {
        BankConfiguration.Read(Config([]), Catalog).Mode.ShouldBe(BankTopology.Unconfigured);

        var single = BankConfiguration.Read(Config(new() { ["Bank:BaseUrl"] = "http://bank.test", ["Bank:BreakAfter"] = "7" }), Catalog);

        single.Mode.ShouldBe(BankTopology.OneBank);
        single.Providers.Single().BreakAfter.ShouldBe(7);
        single.Tenants.ShouldBeNull();
    }

    [Fact]
    public void Each_provider_reads_its_own_url_timeout_retry_breaker_and_bulkhead()
    {
        var bank = BankConfiguration.Read(Config(TwoBanks()), Catalog);

        bank.Mode.ShouldBe(BankTopology.Routed);
        var a = bank.Providers.Single(p => p.Name == "bank-a");
        var b = bank.Providers.Single(p => p.Name == "bank-b");
        (a.Adapter, a.BaseUrl.Host, a.Timeout, a.BreakAfter, a.RetryAttempts, a.MaxConcurrency).ShouldBe(("transfers-v1", "bank-a.test", TimeSpan.FromSeconds(3), 2, 1, 2));
        (b.Adapter, b.BaseUrl.Host, b.Timeout, b.BreakAfter, b.RetryAttempts, b.MaxConcurrency).ShouldBe(("payments-v2", "bank-b.test", TimeSpan.FromSeconds(20), 9, 4, 64));
        bank.Tenants!.ProviderFor("us").ShouldBe("bank-b");
    }

    [Theory]
    [InlineData("Bank:Tenants:uk", "bank-z", "bank-z")]
    [InlineData("Bank:Providers:bank-a:Adapter", "swift-mt103", "Adapter")]
    [InlineData("Bank:Providers:bank-a:BaseUrl", "not a url", "BaseUrl")]
    [InlineData("Bank:Providers:bank-a:BaseUrl", "ftp://bank-a.test", "BaseUrl")]
    [InlineData("Bank:Providers:bank-a:ApiKey", "", "ApiKey")]
    [InlineData("Bank:Providers:bank-a:BreakAfter", "0", "BreakAfter")]
    [InlineData("Bank:Providers:bank-b:TimeoutSeconds", "-1", "TimeoutSeconds")]
    [InlineData("Bank:Tenants:atlantis", "bank-a", "atlantis")]
    [InlineData("Bank:BaseUrl", "http://bank.test", "Bank:BaseUrl")]
    [InlineData("Bank:WebhookSecret", "whsec_shared", "Bank:WebhookSecret")]
    public void A_misconfigured_bank_stops_startup_and_names_the_setting(string key, string value, string named)
    {
        var values = TwoBanks();
        values[key] = value;

        Refused(values).Message.ShouldContain(named);
    }

    [Fact]
    public void Tenants_routed_to_providers_that_were_never_declared_are_refused()
    {
        Refused(new() { ["Bank:Tenants:uk"] = "bank-a" }).Message.ShouldContain("Bank:Providers is empty");
    }

    private static (BankRegistry Registry, StubBankHandler A, StubBankHandler B) Registry(HttpStatusCode a, HttpStatusCode b)
    {
        var stubA = new StubBankHandler(a);
        var stubB = new StubBankHandler(b);
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddBank(Config(TwoBanks()));
        services.AddHttpClient(BankRegistry.ClientName("bank-a")).ConfigurePrimaryHttpMessageHandler(() => stubA);
        services.AddHttpClient(BankRegistry.ClientName("bank-b")).ConfigurePrimaryHttpMessageHandler(() => stubB);
        var sp = services.BuildServiceProvider();
        return (sp.GetRequiredService<BankRegistry>(), stubA, stubB);
    }

    private static BankTransferRequest Transfer(string tenant) => new(Guid.NewGuid().ToString("N"), tenant, "GBP", 1, "GB29NWBK60161331926819");

    [Fact]
    public void Two_tenants_resolve_to_two_provider_instances_with_separate_breakers_and_bulkheads()
    {
        var (registry, _, _) = Registry(HttpStatusCode.OK, HttpStatusCode.OK);

        var uk = registry.For("uk");
        var us = registry.For("us");

        uk.ProviderName.ShouldBe("bank-a");
        us.ProviderName.ShouldBe("bank-b");
        uk.Provider.ShouldNotBeSameAs(us.Provider);
        registry.Providers["bank-a"].Breaker.ShouldNotBeSameAs(registry.Providers["bank-b"].Breaker);
        registry.Providers["bank-a"].Bulkhead.ShouldNotBeSameAs(registry.Providers["bank-b"].Bulkhead);
        Should.Throw<BankNotConfiguredException>(() => registry.For("br"));
    }

    [Fact]
    public async Task A_failing_bank_opens_its_own_breaker_and_the_other_bank_stays_closed_and_working()
    {
        var (registry, a, b) = Registry(HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);

        for (var i = 0; i < 4; i++)
        {
            await Should.ThrowAsync<BankUnavailableException>(() => registry.For("uk").Provider.CreateTransferAsync(Transfer("uk"), default));
        }

        registry.Providers["bank-a"].Breaker.State.ShouldBe(CircuitState.Open);
        a.Calls.ShouldBe(2);
        await registry.For("us").Provider.GetStatementAsync(default);
        registry.Providers["bank-b"].Breaker.State.ShouldBe(CircuitState.Closed);
        b.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_hanging_bank_fills_only_its_own_bulkhead_and_refuses_at_once_while_the_other_bank_answers()
    {
        var (registry, a, _) = Registry(HttpStatusCode.OK, HttpStatusCode.OK);
        a.Hang = true;

        var stuck = new[]
        {
            registry.For("uk").Provider.GetStatementAsync(default),
            registry.For("uk").Provider.GetStatementAsync(default),
        };
        registry.Providers["bank-a"].Bulkhead.InFlight.ShouldBe(2);

        var refused = await Should.ThrowAsync<BankUnavailableException>(() => registry.For("uk").Provider.GetStatementAsync(default));
        refused.Message.ShouldContain("bank-a");
        (await registry.For("us").Provider.GetStatementAsync(default)).ShouldBeEmpty();
        registry.Providers["bank-a"].Breaker.State.ShouldBe(CircuitState.Closed);

        a.Release();
        await Task.WhenAll(stuck);
        registry.Providers["bank-a"].Bulkhead.InFlight.ShouldBe(0);
    }

    private static Harness Routed(ScriptedBank? other = null) => new(banks: new MapRegistry(new()
    {
        [Harness.Tenant] = new BankRoute("bank-a", new ScriptedBank()),
        ["us"] = new BankRoute("bank-b", other ?? new ScriptedBank()),
    }));

    [Fact]
    public async Task A_payout_for_a_tenant_without_a_bank_is_refused_before_any_money_is_held()
    {
        var bank = new ScriptedBank();
        var h = new Harness(banks: new MapRegistry(new() { ["us"] = new BankRoute("bank-b", bank) }));
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);

        var result = await h.Send<RequestPayoutCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 40_00, "GB29NWBK60161331926819", Guid.NewGuid().ToString()));

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("payout.bank_not_configured");
        (await h.Wallet(customer)).ShouldBe(100_00);
        (await h.Journals.BalanceAsync(AccountCode.Hold(Harness.Tenant, customer, Harness.Ccy), default)).ShouldBe(0);
        bank.Calls.ShouldBe(0);
        h.Bank.Calls.ShouldBe(0);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_bank_event_tagged_with_another_tenants_bank_is_not_applied()
    {
        var h = Routed();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 100_00);
        var id = (await h.Send<RequestPayoutCommand, Guid>(new(Harness.Tenant, customer, Harness.Ccy, 30_00, "GB29NWBK60161331926819", Guid.NewGuid().ToString()))).Value;

        var foreign = await h.Send<ApplyBankEventCommand, Unit>(new(BankEventTypes.Settled, id.ToString("N"), "tr_x", 30_00, Harness.Ccy, "evt-1", "bank-b"));
        var payouts = h.Sp.GetRequiredService<IAggregateRepository<Payout, Guid>>();

        foreign.Error.Code.ShouldBe("payout.wrong_bank");
        (await payouts.LoadAsync(id, default))!.Status.ShouldBe(PayoutStatus.Submitted);

        (await h.Send<ApplyBankEventCommand, Unit>(new(BankEventTypes.Settled, id.ToString("N"), "tr_x", 30_00, Harness.Ccy, "evt-2", "bank-a"))).IsSuccess.ShouldBeTrue();
        (await payouts.LoadAsync(id, default))!.Status.ShouldBe(PayoutStatus.Settled);
    }
}
