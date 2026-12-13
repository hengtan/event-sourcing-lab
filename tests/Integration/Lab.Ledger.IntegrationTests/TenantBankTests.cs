using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Lab.Auth;
using Lab.Banking;
using Lab.FakeBank.Api;
using Lab.Ledger.Contracts;
using Lab.Ledger.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.IntegrationTests;

/// <summary>One fake bank host speaking both wire protocols. Each instance is a separate bank with its own key, secret and faults.</summary>
public sealed class FakeBankHost : IAsyncDisposable
{
    private sealed class Sink : IWebhookSink
    {
        public Func<string, string, Task<bool>>? Deliver { get; set; }

        public Task<bool> DeliverAsync(string body, string signature, CancellationToken ct) =>
            Deliver?.Invoke(body, signature) ?? Task.FromResult(false);
    }

    private readonly WebApplicationFactory<FakeBankEngine> _host;
    private readonly Sink _sink = new();

    public FakeBankHost(string apiKey, string secret)
    {
        ApiKey = apiKey;
        Secret = secret;
        _host = new WebApplicationFactory<FakeBankEngine>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bank:ApiKey", apiKey);
            b.UseSetting("Webhook:Secret", secret);
            b.UseSetting("Dispatch:IntervalMs", "3600000");
            b.ConfigureTestServices(s => s.AddSingleton<IWebhookSink>(_sink));
        });
        Admin = _host.CreateClient();
        Admin.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
    }

    public string ApiKey { get; }

    public string Secret { get; }

    public HttpClient Admin { get; }

    public FakeBankEngine Engine => _host.Services.GetRequiredService<FakeBankEngine>();

    public HttpMessageHandler Handler() => _host.Server.CreateHandler();

    public void DeliverTo(HttpClient ledger, string path) => _sink.Deliver = async (body, signature) =>
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add(WebhookSignature.Header, signature);
        using var response = await ledger.SendAsync(request);
        return response.IsSuccessStatusCode;
    };

    public async Task Chaos(ChaosSettings settings) => (await Admin.PostAsJsonAsync("/_chaos", settings)).EnsureSuccessStatusCode();

    public async Task<int> Flush() =>
        (await (await Admin.PostAsync("/_flush", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("delivered").GetInt32();

    public async Task<BankStats> Stats() => (await Admin.GetFromJsonAsync<BankStats>("/_stats"))!;

    public async ValueTask DisposeAsync()
    {
        Admin.Dispose();
        await _host.DisposeAsync();
    }
}

/// <summary>
/// Two partner banks behind one ledger: tenant uk on bank A (the transfers protocol), tenant us on bank B (the payments protocol).
/// Tenant br is in the catalog but has no bank on purpose.
/// </summary>
public sealed class TenantBankLab : IAsyncDisposable
{
    public static readonly AuthSettings Auth = new(new string('t', 48));

    private readonly WebApplicationFactory<Program> _ledgerHost;

    public const string KeyA = "key-a";
    public const string SecretA = "whsec_a";
    public const string KeyB = "key-b";
    public const string SecretB = "whsec_b";

    public FakeBankHost BankA { get; } = new(KeyA, SecretA);

    public FakeBankHost BankB { get; } = new(KeyB, SecretB);

    public HttpClient Ledger { get; }

    public static Dictionary<string, string?> Settings(int breakAfter) => new()
    {
        ["Bank:Providers:bank-a:Adapter"] = HttpBankingProvider.Adapter,
        ["Bank:Providers:bank-a:BaseUrl"] = "http://bank-a.test",
        ["Bank:Providers:bank-a:ApiKey"] = KeyA,
        ["Bank:Providers:bank-a:WebhookSecret"] = SecretA,
        ["Bank:Providers:bank-a:RetryAttempts"] = "2",
        ["Bank:Providers:bank-a:RetryBaseMs"] = "1",
        ["Bank:Providers:bank-a:BreakAfter"] = breakAfter.ToString(),
        ["Bank:Providers:bank-a:BreakSeconds"] = "60",
        ["Bank:Providers:bank-b:Adapter"] = PaymentsV2BankingProvider.Adapter,
        ["Bank:Providers:bank-b:BaseUrl"] = "http://bank-b.test",
        ["Bank:Providers:bank-b:ApiKey"] = KeyB,
        ["Bank:Providers:bank-b:WebhookSecret"] = SecretB,
        ["Bank:Providers:bank-b:RetryAttempts"] = "2",
        ["Bank:Providers:bank-b:RetryBaseMs"] = "1",
        ["Bank:Providers:bank-b:BreakAfter"] = breakAfter.ToString(),
        ["Bank:Providers:bank-b:BreakSeconds"] = "60",
        ["Bank:Tenants:uk"] = "bank-a",
        ["Bank:Tenants:us"] = "bank-b",
    };

    public TenantBankLab(int breakAfter = 3)
    {
        _ledgerHost = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:SigningKey", Auth.SigningKey);
            foreach (var (key, value) in Settings(breakAfter))
            {
                b.UseSetting(key, value);
            }

            b.ConfigureTestServices(s =>
            {
                s.AddHttpClient(BankRegistry.ClientName("bank-a")).ConfigurePrimaryHttpMessageHandler(() => BankA.Handler());
                s.AddHttpClient(BankRegistry.ClientName("bank-b")).ConfigurePrimaryHttpMessageHandler(() => BankB.Handler());
            });
        });
        Ledger = _ledgerHost.CreateClient();
        BankA.DeliverTo(Ledger, "/webhooks/bank/bank-a");
        BankB.DeliverTo(Ledger, "/webhooks/bank/bank-b");
    }

    public static string Currency(string tenant) => tenant switch { "uk" => "GBP", "us" => "USD", _ => "BRL" };

    private static string Token(string subject, string role, string tenant) =>
        new TokenIssuer(Auth, TimeProvider.System).Issue(subject, role, TimeSpan.FromMinutes(5), tenant).Value;

    private static HttpRequestMessage Req(HttpMethod method, string url, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    public async Task Fund(string tenant, Guid customer, long amount) =>
        (await Ledger.SendAsync(Req(HttpMethod.Post, "/wallets/fund", Token("bank", LabRoles.Service, tenant), new FundWalletRequest(customer, Currency(tenant), amount))))
            .StatusCode.ShouldBe(HttpStatusCode.Created);

    public Task<HttpResponseMessage> RequestPayout(string tenant, Guid customer, long amount, string destination = "GB29NWBK60161331926819") =>
        Ledger.SendAsync(Req(HttpMethod.Post, "/payouts", Token(customer.ToString(), LabRoles.Customer, tenant), new RequestPayoutRequest(customer, Currency(tenant), amount, destination)));

    public async Task<PayoutResponse> Payout(string tenant, Guid customer, long amount)
    {
        var response = await RequestPayout(tenant, customer, amount);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<PayoutResponse>())!;
    }

    public async Task<PayoutResponse> Get(string tenant, Guid customer, Guid id) =>
        (await (await Ledger.SendAsync(Req(HttpMethod.Get, $"/payouts/{id}", Token(customer.ToString(), LabRoles.Customer, tenant)))).Content.ReadFromJsonAsync<PayoutResponse>())!;

    public async Task<WalletResponse> Wallet(string tenant, Guid customer) =>
        (await (await Ledger.SendAsync(Req(HttpMethod.Get, $"/wallets/{customer}/{Currency(tenant)}", Token(customer.ToString(), LabRoles.Customer, tenant))))
            .Content.ReadFromJsonAsync<WalletResponse>())!;

    public Task<HttpResponseMessage> Reconcile(string tenant) =>
        Ledger.SendAsync(Req(HttpMethod.Post, "/ops/reconciliations", Token("ops", LabRoles.Operator, tenant), new RunReconciliationRequest(Currency(tenant))));

    public async ValueTask DisposeAsync()
    {
        Ledger.Dispose();
        await _ledgerHost.DisposeAsync();
        await BankA.DisposeAsync();
        await BankB.DisposeAsync();
    }
}

public class TenantBankTests
{
    [Fact]
    public async Task Two_tenants_are_routed_to_two_different_banks_and_each_settles_through_its_own_webhook()
    {
        await using var lab = new TenantBankLab();
        Guid uk = Guid.NewGuid(), us = Guid.NewGuid();
        await lab.Fund("uk", uk, 500_00);
        await lab.Fund("us", us, 700_00);

        var ukPayout = await lab.Payout("uk", uk, 120_00);
        var usPayout = await lab.Payout("us", us, 230_00);

        lab.BankA.Engine.Transfers().Select(t => t.Request.Reference).ShouldBe([ukPayout.PayoutId.ToString("N")]);
        lab.BankB.Engine.Transfers().Select(t => t.Request.Reference).ShouldBe([usPayout.PayoutId.ToString("N")]);
        lab.BankA.Engine.Transfers().Single().Request.Currency.ShouldBe("GBP");
        lab.BankB.Engine.Transfers().Single().Request.Currency.ShouldBe("USD");

        await lab.BankA.Flush();
        await lab.BankB.Flush();

        (await lab.Get("uk", uk, ukPayout.PayoutId)).Status.ShouldBe("Settled");
        (await lab.Get("us", us, usPayout.PayoutId)).Status.ShouldBe("Settled");
        (await lab.Wallet("uk", uk)).BalanceMinor.ShouldBe(380_00);
        (await lab.Wallet("us", us)).BalanceMinor.ShouldBe(470_00);
    }

    [Fact]
    public async Task A_failing_bank_for_tenant_uk_opens_only_its_own_breaker_and_tenant_us_keeps_paying_out()
    {
        await using var lab = new TenantBankLab(breakAfter: 3);
        await lab.BankA.Chaos(new ChaosSettings { FailBeforeRate = 1.0 });
        var ukCustomers = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToList();
        var usCustomers = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToList();
        foreach (var c in ukCustomers)
        {
            await lab.Fund("uk", c, 100_00);
        }

        foreach (var c in usCustomers)
        {
            await lab.Fund("us", c, 100_00);
        }

        foreach (var c in ukCustomers)
        {
            (await lab.Payout("uk", c, 10_00)).Status.ShouldBe("Requested");
        }

        var callsWhileOpen = (await lab.BankA.Stats()).Requests;
        (await lab.Payout("uk", ukCustomers[0], 10_00)).Status.ShouldBe("Requested");
        (await lab.BankA.Stats()).Requests.ShouldBe(callsWhileOpen);
        callsWhileOpen.ShouldBe(3);

        foreach (var c in usCustomers)
        {
            (await lab.Payout("us", c, 10_00)).Status.ShouldBe("Settled");
        }

        foreach (var c in usCustomers)
        {
            (await lab.Wallet("us", c)).BalanceMinor.ShouldBe(90_00);
        }

        lab.BankB.Engine.Transfers().Count.ShouldBe(4);
        lab.BankA.Engine.Transfers().ShouldBeEmpty();
        foreach (var c in ukCustomers)
        {
            (await lab.Wallet("uk", c)).HeldMinor.ShouldBeGreaterThan(0);
        }
    }

    [Fact]
    public async Task A_tenant_without_a_bank_is_refused_and_nothing_is_held_or_sent_anywhere()
    {
        await using var lab = new TenantBankLab();
        var customer = Guid.NewGuid();
        await lab.Fund("br", customer, 100_00);

        var response = await lab.RequestPayout("br", customer, 40_00);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).ShouldContain("payout.bank_not_configured");
        var wallet = await lab.Wallet("br", customer);
        wallet.BalanceMinor.ShouldBe(100_00);
        wallet.HeldMinor.ShouldBe(0);
        lab.BankA.Engine.Transfers().ShouldBeEmpty();
        lab.BankB.Engine.Transfers().ShouldBeEmpty();
        (await lab.BankA.Stats()).Requests.ShouldBe(0);
        (await lab.BankB.Stats()).Requests.ShouldBe(0);

        var reconcile = await lab.Reconcile("br");
        reconcile.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await reconcile.Content.ReadAsStringAsync()).ShouldContain("bank.not_configured");
    }

    [Fact]
    public async Task One_bank_cannot_settle_a_payout_of_a_tenant_routed_to_the_other_bank()
    {
        await using var lab = new TenantBankLab();
        await lab.BankB.Chaos(new ChaosSettings { SettleDelayMs = 3_600_000 });
        var customer = Guid.NewGuid();
        await lab.Fund("us", customer, 100_00);
        var payout = await lab.Payout("us", customer, 60_00);
        payout.Status.ShouldBe("Submitted");

        var forged = new BankEvent("evt_cross", BankEventTypes.Settled, payout.PayoutId.ToString("N"), "tr_cross", 60_00, "USD", DateTimeOffset.UtcNow);
        var body = JsonSerializer.Serialize(forged, BankJson.Options);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/bank/bank-a") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add(WebhookSignature.Header, WebhookSignature.Sign(lab.BankA.Secret, DateTimeOffset.UtcNow, body));
        var response = await lab.Ledger.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldContain("payout.wrong_bank");
        (await lab.Get("us", customer, payout.PayoutId)).Status.ShouldBe("Submitted");

        using var signedByA = new HttpRequestMessage(HttpMethod.Post, "/webhooks/bank/bank-b") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        signedByA.Headers.Add(WebhookSignature.Header, WebhookSignature.Sign(lab.BankA.Secret, DateTimeOffset.UtcNow, body));
        (await lab.Ledger.SendAsync(signedByA)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await lab.Get("us", customer, payout.PayoutId)).Status.ShouldBe("Submitted");
    }

    [Fact]
    public async Task One_tenant_cannot_read_or_advance_another_tenants_payout()
    {
        await using var lab = new TenantBankLab();
        await lab.BankA.Chaos(new ChaosSettings { SettleDelayMs = 3_600_000 });
        var customer = Guid.NewGuid();
        await lab.Fund("uk", customer, 100_00);
        var payout = await lab.Payout("uk", customer, 30_00);
        var foreign = new TokenIssuer(TenantBankLab.Auth, TimeProvider.System).Issue(customer.ToString(), LabRoles.Customer, TimeSpan.FromMinutes(5), "us").Value;

        foreach (var (method, url) in new[] { (HttpMethod.Get, $"/payouts/{payout.PayoutId}"), (HttpMethod.Post, $"/payouts/{payout.PayoutId}/advance") })
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", foreign);
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var response = await lab.Ledger.SendAsync(request);
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await response.Content.ReadAsStringAsync()).ShouldContain("aggregate.not_found");
        }

        (await lab.Get("uk", customer, payout.PayoutId)).Status.ShouldBe("Submitted");
        (await lab.Wallet("us", customer)).BalanceMinor.ShouldBe(0);
    }

    [Fact]
    public async Task Reconciliation_reads_the_statement_of_the_tenants_own_bank()
    {
        await using var lab = new TenantBankLab();
        Guid uk = Guid.NewGuid(), us = Guid.NewGuid();
        await lab.Fund("uk", uk, 100_00);
        await lab.Fund("us", us, 100_00);
        await lab.Payout("uk", uk, 10_00);
        await lab.Payout("us", us, 20_00);
        await lab.BankA.Flush();
        await lab.BankB.Flush();

        var ukReport = (await (await lab.Reconcile("uk")).Content.ReadFromJsonAsync<ReconciliationResponse>())!;
        var usReport = (await (await lab.Reconcile("us")).Content.ReadFromJsonAsync<ReconciliationResponse>())!;

        ukReport.BankLines.ShouldBe(1);
        ukReport.Divergences.ShouldBeEmpty();
        usReport.BankLines.ShouldBe(1);
        usReport.Divergences.ShouldBeEmpty();
    }

    [Fact]
    public void A_tenant_routed_to_a_provider_that_does_not_exist_stops_the_ledger_from_starting()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Bank:Providers:bank-a:Adapter"] = HttpBankingProvider.Adapter,
            ["Bank:Providers:bank-a:BaseUrl"] = "http://bank-a.test",
            ["Bank:Providers:bank-a:ApiKey"] = "k",
            ["Bank:Tenants:uk"] = "bank-z",
        };
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            foreach (var (key, value) in settings)
            {
                b.UseSetting(key, value);
            }
        });

        var failure = Should.Throw<InvalidOperationException>(() => factory.CreateClient());

        failure.Message.ShouldContain("bank-z");
    }
}

/// <summary>
/// What every bank adapter promises, written once and run against every adapter the routed configuration names, built through the same
/// registration the ledger uses. A new bank's adapter joins this suite by adding its tenant to the configuration.
/// </summary>
public sealed class BankingContractTests : IAsyncDisposable
{
    private readonly FakeBankHost _a = new(TenantBankLab.KeyA, TenantBankLab.SecretA);
    private readonly FakeBankHost _b = new(TenantBankLab.KeyB, TenantBankLab.SecretB);
    private readonly ServiceProvider _services;

    private static IReadOnlyList<string> TenantNames() => [.. Configuration().GetSection("Bank:Tenants").GetChildren().Select(c => c.Key)];

    public static TheoryData<string> Tenants()
    {
        var data = new TheoryData<string>();
        foreach (var tenant in TenantNames())
        {
            data.Add(tenant);
        }

        return data;
    }

    private static IConfiguration Configuration() =>
        new ConfigurationBuilder().AddInMemoryCollection(TenantBankLab.Settings(breakAfter: 100)).Build();

    public BankingContractTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddBank(Configuration());
        services.AddHttpClient(BankRegistry.ClientName("bank-a")).ConfigurePrimaryHttpMessageHandler(() => _a.Handler());
        services.AddHttpClient(BankRegistry.ClientName("bank-b")).ConfigurePrimaryHttpMessageHandler(() => _b.Handler());
        _services = services.BuildServiceProvider();
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    private IBankingProvider Bank(string tenant) => _services.GetRequiredService<IBankingProviderRegistry>().For(tenant).Provider;

    private static BankTransferRequest Request(string tenant, long amount = 42_00, string destination = "GB29NWBK60161331926819") =>
        new(Guid.NewGuid().ToString("N"), tenant, TenantBankLab.Currency(tenant), amount, destination);

    [Fact]
    public void Both_adapters_are_covered()
    {
        var registry = _services.GetRequiredService<BankRegistry>();
        TenantNames().Select(t => registry.Providers[registry.For(t).ProviderName].Settings.Adapter).Distinct().Order()
            .ShouldBe([PaymentsV2BankingProvider.Adapter, HttpBankingProvider.Adapter]);
    }

    [Theory]
    [MemberData(nameof(Tenants))]
    public async Task A_transfer_echoes_the_request_in_minor_units(string tenant)
    {
        var request = Request(tenant);

        var transfer = await Bank(tenant).CreateTransferAsync(request, default);

        transfer.Reference.ShouldBe(request.Reference);
        transfer.AmountMinor.ShouldBe(request.AmountMinor);
        transfer.Currency.ShouldBe(request.Currency);
        transfer.TransferId.ShouldNotBeNullOrWhiteSpace();
        transfer.Status.ShouldNotBe(BankTransferStatus.Failed);
    }

    [Theory]
    [MemberData(nameof(Tenants))]
    public async Task The_same_reference_twice_returns_the_same_transfer(string tenant)
    {
        var request = Request(tenant);

        var first = await Bank(tenant).CreateTransferAsync(request, default);
        var second = await Bank(tenant).CreateTransferAsync(request, default);

        second.TransferId.ShouldBe(first.TransferId);
    }

    [Theory]
    [MemberData(nameof(Tenants))]
    public async Task The_same_reference_with_another_amount_is_refused(string tenant)
    {
        var request = Request(tenant);
        await Bank(tenant).CreateTransferAsync(request, default);

        var refused = await Should.ThrowAsync<BankRejectedException>(() => Bank(tenant).CreateTransferAsync(request with { AmountMinor = 1 }, default));

        refused.Code.ShouldBe("bank.reference_reused");
    }

    [Theory]
    [MemberData(nameof(Tenants))]
    public async Task A_closed_destination_is_refused_for_good(string tenant)
    {
        var refused = await Should.ThrowAsync<BankRejectedException>(() => Bank(tenant).CreateTransferAsync(Request(tenant, destination: "closed-account"), default));

        refused.Code.ShouldBe("bank.destination_closed");
    }

    [Theory]
    [MemberData(nameof(Tenants))]
    public async Task A_transfer_is_found_by_reference_and_an_unknown_reference_is_null(string tenant)
    {
        var request = Request(tenant);
        var created = await Bank(tenant).CreateTransferAsync(request, default);

        (await Bank(tenant).GetTransferAsync(request.Reference, default))!.TransferId.ShouldBe(created.TransferId);
        (await Bank(tenant).GetTransferAsync(Guid.NewGuid().ToString("N"), default)).ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(Tenants))]
    public async Task A_settled_transfer_shows_on_the_statement_with_its_amount(string tenant)
    {
        var request = Request(tenant, amount: 17_25);
        await Bank(tenant).CreateTransferAsync(request, default);

        var line = (await Bank(tenant).GetStatementAsync(default)).Single(l => l.Reference == request.Reference);

        line.AmountMinor.ShouldBe(17_25);
        line.Currency.ShouldBe(request.Currency);
    }

    [Theory]
    [MemberData(nameof(Tenants))]
    public async Task A_bank_that_answers_5xx_is_unavailable_not_a_refusal(string tenant)
    {
        var host = _services.GetRequiredService<BankRegistry>().For(tenant).ProviderName == "bank-a" ? _a : _b;
        await host.Chaos(new ChaosSettings { FailBeforeRate = 1.0 });

        await Should.ThrowAsync<BankUnavailableException>(() => Bank(tenant).CreateTransferAsync(Request(tenant), default));
    }
}
