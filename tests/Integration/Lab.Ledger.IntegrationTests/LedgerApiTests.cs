using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Auth;
using Lab.Ledger.Application;
using Lab.Ledger.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.IntegrationTests;

public sealed class LedgerApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly AuthSettings Settings = new(new string('l', 48));

    private readonly WebApplicationFactory<Program> _factory;

    public LedgerApiTests(WebApplicationFactory<Program> factory) =>
        _factory = factory.WithWebHostBuilder(b => b.UseSetting("Auth:SigningKey", Settings.SigningKey));

    private static string Token(string subject, string role, string tenant = "uk") =>
        new TokenIssuer(Settings, TimeProvider.System).Issue(subject, role, TimeSpan.FromMinutes(5), tenant).Value;

    private static HttpRequestMessage Req(HttpMethod method, string url, string token, object? body = null, bool idempotent = false)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (idempotent)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        }

        return request;
    }

    private static async Task Fund(HttpClient client, Guid customer, long amount, string tenant = "uk", string currency = "GBP")
    {
        var response = await client.SendAsync(Req(HttpMethod.Post, "/wallets/fund", Token("bank", LabRoles.Service, tenant), new FundWalletRequest(customer, currency, amount), idempotent: true));
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    /// <summary>
    /// The architecture rules build the Ledger's own registrations; this one asks the real host, Program.cs included, so a fault point
    /// added anywhere in its composition is caught too.
    /// </summary>
    [Fact]
    public void The_real_ledger_host_answers_every_fault_point_with_the_no_op()
    {
        _factory.Services.GetServices<IFaultPoint>().ShouldHaveSingleItem().ShouldBeSameAs(NoFaultPoint.Instance);
        _factory.Services.GetRequiredService<IFaultPoint>().ShouldBeSameAs(NoFaultPoint.Instance);
    }

    [Fact]
    public async Task A_deposit_runs_from_fund_to_redeem_over_http()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        var token = Token(customer.ToString(), LabRoles.Customer);
        await Fund(client, customer, 1_000_00);

        var open = await client.SendAsync(Req(HttpMethod.Post, "/deposits", token, new OpenDepositRequest(customer, "GBP", 800_00, 30, 250, "acme"), idempotent: true));
        open.StatusCode.ShouldBe(HttpStatusCode.Created);
        var deposit = (await open.Content.ReadFromJsonAsync<DepositResponse>())!;
        var wallet = (await (await client.SendAsync(Req(HttpMethod.Get, $"/wallets/{customer}/GBP", token))).Content.ReadFromJsonAsync<WalletResponse>())!;

        deposit.Status.ShouldBe("Active");
        deposit.RewardMinor.ShouldBe(20_00);
        wallet.BalanceMinor.ShouldBe(220_00);
        wallet.DepositedMinor.ShouldBe(800_00);
    }

    [Fact]
    public async Task A_card_payment_is_authorized_captured_and_settled()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        var token = Token(customer.ToString(), LabRoles.Customer);
        await Fund(client, customer, 100_00);

        var auth = await client.SendAsync(Req(HttpMethod.Post, "/card-payments", token, new AuthorizeCardRequest(customer, "GBP", 40_00, "coffee"), idempotent: true));
        auth.StatusCode.ShouldBe(HttpStatusCode.Created);
        var id = (await auth.Content.ReadFromJsonAsync<CardPaymentResponse>())!.PaymentId;
        var network = Token("card-network", LabRoles.Service);
        var capture = await client.SendAsync(Req(HttpMethod.Post, $"/card-payments/{id}/capture", network, new CaptureCardRequest(25_00), idempotent: true));
        var settle = await client.SendAsync(Req(HttpMethod.Post, $"/card-payments/{id}/settle", network, idempotent: true));

        capture.StatusCode.ShouldBe(HttpStatusCode.OK);
        settle.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await settle.Content.ReadFromJsonAsync<CardPaymentResponse>())!.Status.ShouldBe("Settled");
        var wallet = (await (await client.SendAsync(Req(HttpMethod.Get, $"/wallets/{customer}/GBP", token))).Content.ReadFromJsonAsync<WalletResponse>())!;
        wallet.BalanceMinor.ShouldBe(75_00);
    }

    [Fact]
    public async Task Only_the_bank_or_the_card_network_can_capture_settle_or_refund()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        var token = Token(customer.ToString(), LabRoles.Customer);
        await Fund(client, customer, 100_00);
        var auth = await client.SendAsync(Req(HttpMethod.Post, "/card-payments", token, new AuthorizeCardRequest(customer, "GBP", 40_00, "coffee"), idempotent: true));
        var id = (await auth.Content.ReadFromJsonAsync<CardPaymentResponse>())!.PaymentId;

        (await client.SendAsync(Req(HttpMethod.Post, $"/card-payments/{id}/capture", token, new CaptureCardRequest(40_00), idempotent: true))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.SendAsync(Req(HttpMethod.Post, $"/card-payments/{id}/settle", token, idempotent: true))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.SendAsync(Req(HttpMethod.Post, $"/card-payments/{id}/refund", token, idempotent: true))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.SendAsync(Req(HttpMethod.Post, $"/card-payments/{id}/reverse", token, idempotent: true))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_capture_replayed_after_the_payment_settled_returns_the_bytes_the_capture_answered_not_the_current_state()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        await Fund(client, customer, 100_00);
        var auth = await client.SendAsync(Req(HttpMethod.Post, "/card-payments", Token(customer.ToString(), LabRoles.Customer), new AuthorizeCardRequest(customer, "GBP", 40_00, "coffee"), idempotent: true));
        var id = (await auth.Content.ReadFromJsonAsync<CardPaymentResponse>())!.PaymentId;
        var network = Token("card-network", LabRoles.Service);
        HttpRequestMessage Capture()
        {
            var r = Req(HttpMethod.Post, $"/card-payments/{id}/capture", network, new CaptureCardRequest(25_00));
            r.Headers.Add("Idempotency-Key", "capture-1");
            return r;
        }

        var first = await client.SendAsync(Capture());
        var firstBody = await first.Content.ReadAsByteArrayAsync();
        (await client.SendAsync(Req(HttpMethod.Post, $"/card-payments/{id}/settle", network, idempotent: true))).StatusCode.ShouldBe(HttpStatusCode.OK);
        var replay = await client.SendAsync(Capture());

        replay.StatusCode.ShouldBe(HttpStatusCode.OK);
        replay.Headers.GetValues("Idempotency-Replayed").ShouldBe(["true"]);
        (await replay.Content.ReadAsByteArrayAsync()).ShouldBe(firstBody);
        (await replay.Content.ReadFromJsonAsync<CardPaymentResponse>())!.Status.ShouldBe("Captured");
    }

    [Fact]
    public async Task A_refused_write_is_not_stored_so_the_same_key_succeeds_once_the_cause_is_fixed()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        var token = Token(customer.ToString(), LabRoles.Customer);
        HttpRequestMessage Authorize()
        {
            var r = Req(HttpMethod.Post, "/card-payments", token, new AuthorizeCardRequest(customer, "GBP", 40_00, "coffee"));
            r.Headers.Add("Idempotency-Key", $"short-{customer}");
            return r;
        }

        var refused = await client.SendAsync(Authorize());
        await Fund(client, customer, 100_00);
        var accepted = await client.SendAsync(Authorize());

        refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        accepted.StatusCode.ShouldBe(HttpStatusCode.Created);
        accepted.Headers.Contains("Idempotency-Replayed").ShouldBeFalse();
    }

    [Fact]
    public async Task Replaying_a_transition_with_the_same_key_returns_the_same_answer()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        var token = Token(customer.ToString(), LabRoles.Customer);
        await Fund(client, customer, 100_00);
        var auth = await client.SendAsync(Req(HttpMethod.Post, "/card-payments", token, new AuthorizeCardRequest(customer, "GBP", 40_00, "coffee"), idempotent: true));
        var id = (await auth.Content.ReadFromJsonAsync<CardPaymentResponse>())!.PaymentId;
        HttpRequestMessage Reverse()
        {
            var r = Req(HttpMethod.Post, $"/card-payments/{id}/reverse", token);
            r.Headers.Add("Idempotency-Key", "reverse-1");
            return r;
        }

        var first = await client.SendAsync(Reverse());
        var second = await client.SendAsync(Reverse());
        var without = await client.SendAsync(Req(HttpMethod.Post, $"/card-payments/{id}/reverse", token));

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.Headers.GetValues("Idempotency-Replayed").ShouldBe(["true"]);
        without.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_customer_cannot_credit_their_own_wallet()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();

        var response = await client.SendAsync(Req(HttpMethod.Post, "/wallets/fund", Token(customer.ToString(), LabRoles.Customer), new FundWalletRequest(customer, "GBP", 1_000_00), idempotent: true));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_customer_cannot_read_another_customers_wallet()
    {
        using var client = _factory.CreateClient();
        var owner = Guid.NewGuid();
        await Fund(client, owner, 10_00);

        var response = await client.SendAsync(Req(HttpMethod.Get, $"/wallets/{owner}/GBP", Token(Guid.NewGuid().ToString(), LabRoles.Customer)));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Another_banks_resource_answers_not_found()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        await Fund(client, customer, 100_00);
        var auth = await client.SendAsync(Req(HttpMethod.Post, "/card-payments", Token(customer.ToString(), LabRoles.Customer), new AuthorizeCardRequest(customer, "GBP", 10_00, "shop"), idempotent: true));
        var id = (await auth.Content.ReadFromJsonAsync<CardPaymentResponse>())!.PaymentId;

        var response = await client.SendAsync(Req(HttpMethod.Get, $"/card-payments/{id}", Token(customer.ToString(), LabRoles.Customer, "us")));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Writes_without_an_idempotency_key_are_refused()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();

        var response = await client.SendAsync(Req(HttpMethod.Post, "/wallets/fund", Token("bank", LabRoles.Service), new FundWalletRequest(customer, "GBP", 10_00)));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Repeating_a_write_with_the_same_key_moves_money_once()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        var request = () =>
        {
            var r = Req(HttpMethod.Post, "/wallets/fund", Token("bank", LabRoles.Service), new FundWalletRequest(customer, "GBP", 10_00));
            r.Headers.Add("Idempotency-Key", "fixed-key");
            return r;
        };

        await client.SendAsync(request());
        await client.SendAsync(request());

        var wallet = (await (await client.SendAsync(Req(HttpMethod.Get, $"/wallets/{customer}/GBP", Token(customer.ToString(), LabRoles.Customer)))).Content.ReadFromJsonAsync<WalletResponse>())!;
        wallet.BalanceMinor.ShouldBe(10_00);
    }

    [Fact]
    public async Task The_trial_balance_is_staff_only_and_balanced()
    {
        using var client = _factory.CreateClient();
        var customer = Guid.NewGuid();
        await Fund(client, customer, 10_00);

        var asCustomer = await client.SendAsync(Req(HttpMethod.Get, "/ledger/trial-balance", Token(customer.ToString(), LabRoles.Customer)));
        var asOperator = await client.SendAsync(Req(HttpMethod.Get, "/ledger/trial-balance", Token("ops", LabRoles.Operator)));

        asCustomer.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        asOperator.StatusCode.ShouldBe(HttpStatusCode.OK);
        var trial = (await asOperator.Content.ReadFromJsonAsync<TrialBalanceResponse>())!;
        trial.Balanced.ShouldBeTrue();
        trial.SumMinor.ShouldBe(0);
    }

    [Fact]
    public async Task An_unauthenticated_call_is_refused()
    {
        using var client = _factory.CreateClient();

        (await client.GetAsync($"/wallets/{Guid.NewGuid()}/GBP")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
