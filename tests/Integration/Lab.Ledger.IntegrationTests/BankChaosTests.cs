using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Lab.Banking;
using Lab.FakeBank.Api;
using Lab.Ledger.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.IntegrationTests;

/// <summary>Two real hosts talking over HTTP in memory: the ledger on one side, the fake bank with its faults turned on the other.</summary>
public sealed class BankLab : IAsyncDisposable
{
    public const string ApiKey = "bank-key";
    public const string Secret = "whsec_lab";

    private sealed class ForwardingSink : IWebhookSink
    {
        public HttpClient? Ledger { get; set; }

        public async Task<bool> DeliverAsync(string body, string signature, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/bank") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add(WebhookSignature.Header, signature);
            using var response = await Ledger!.SendAsync(request, ct);
            return response.IsSuccessStatusCode;
        }
    }

    private readonly WebApplicationFactory<FakeBankEngine> _bankHost;
    private readonly WebApplicationFactory<Program> _ledgerHost;

    public HttpClient Bank { get; }

    public HttpClient Ledger { get; }

    public FakeBankEngine Engine => _bankHost.Services.GetRequiredService<FakeBankEngine>();

    public BankLab(int breakAfter = 1000, int breakSeconds = 60, int retryAttempts = 3, string? webhookSecret = Secret)
    {
        var sink = new ForwardingSink();
        _bankHost = new WebApplicationFactory<FakeBankEngine>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bank:ApiKey", ApiKey);
            b.UseSetting("Webhook:Secret", Secret);
            b.UseSetting("Dispatch:IntervalMs", "3600000");
            b.ConfigureTestServices(s => s.AddSingleton<IWebhookSink>(sink));
        });
        Bank = _bankHost.CreateClient();
        Bank.DefaultRequestHeaders.Add("X-Api-Key", ApiKey);

        _ledgerHost = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bank:BaseUrl", "http://bank.test");
            b.UseSetting("Bank:ApiKey", ApiKey);
            b.UseSetting("Bank:RetryAttempts", retryAttempts.ToString());
            b.UseSetting("Bank:RetryBaseMs", "1");
            b.UseSetting("Bank:BreakAfter", breakAfter.ToString());
            b.UseSetting("Bank:BreakSeconds", breakSeconds.ToString());
            if (webhookSecret is not null)
            {
                b.UseSetting("Bank:WebhookSecret", webhookSecret);
            }

            b.ConfigureTestServices(s => s.AddHttpClient(nameof(IBankingProvider)).ConfigurePrimaryHttpMessageHandler(() => _bankHost.Server.CreateHandler()));
        });
        Ledger = _ledgerHost.CreateClient();
        sink.Ledger = Ledger;
    }

    public async Task Chaos(ChaosSettings settings) =>
        (await Bank.PostAsJsonAsync("/_chaos", settings)).EnsureSuccessStatusCode();

    public async Task<int> Flush() =>
        (await (await Bank.PostAsync("/_flush", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("delivered").GetInt32();

    public async Task<BankStats> Stats() => (await Bank.GetFromJsonAsync<BankStats>("/_stats"))!;

    public async Task Fund(Guid customer, long amount)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/wallets/fund") { Content = JsonContent.Create(new FundWalletRequest(customer, "GBP", amount)) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        (await Ledger.SendAsync(request)).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    public async Task<PayoutResponse> Request(Guid customer, long amount, string destination = "GB29NWBK60161331926819")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/payouts") { Content = JsonContent.Create(new RequestPayoutRequest(customer, "GBP", amount, destination)) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await Ledger.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<PayoutResponse>())!;
    }

    public async Task<PayoutResponse> Get(Guid id) => (await Ledger.GetFromJsonAsync<PayoutResponse>($"/payouts/{id}"))!;

    public async Task Advance(Guid id)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/payouts/{id}/advance");
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        await Ledger.SendAsync(request);
    }

    public async Task<WalletResponse> Wallet(Guid customer) => (await Ledger.GetFromJsonAsync<WalletResponse>($"/wallets/{customer}/GBP"))!;

    public async Task<TrialBalanceResponse> Trial() => (await Ledger.GetFromJsonAsync<TrialBalanceResponse>("/ledger/trial-balance"))!;

    public async ValueTask DisposeAsync()
    {
        Bank.Dispose();
        Ledger.Dispose();
        await _bankHost.DisposeAsync();
        await _ledgerHost.DisposeAsync();
    }
}

public class BankChaosTests
{
    private static bool Terminal(PayoutResponse p) => p.Status is "Settled" or "Failed";

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(2026)]
    public async Task With_every_fault_on_no_money_vanishes_and_none_is_paid_twice(int seed)
    {
        await using var lab = new BankLab();
        await lab.Chaos(new ChaosSettings
        {
            Seed = seed, FailBeforeRate = 0.25, TimeoutAfterRate = 0.25, RejectRate = 0.2,
            DuplicateWebhookRate = 0.3, ReorderRate = 0.5, WebhookFailRate = 0.3,
        });
        var customers = Enumerable.Range(0, 30).Select(_ => Guid.NewGuid()).ToList();
        foreach (var customer in customers)
        {
            await lab.Fund(customer, 1_000_00);
        }

        var payouts = new List<Guid>();
        foreach (var customer in customers)
        {
            payouts.Add((await lab.Request(customer, 100_00)).PayoutId);
        }

        for (var round = 0; round < 120; round++)
        {
            await lab.Flush();
            var states = new List<PayoutResponse>();
            foreach (var id in payouts)
            {
                var payout = await lab.Get(id);
                if (payout.Status == "Requested")
                {
                    await lab.Advance(id);
                }

                states.Add(payout);
            }

            if (states.All(Terminal) && (await lab.Stats()).Queued == 0)
            {
                break;
            }
        }

        var final = new List<PayoutResponse>();
        foreach (var id in payouts)
        {
            final.Add(await lab.Get(id));
        }

        final.ShouldAllBe(p => Terminal(p), "every payout reached an outcome");
        var stats = await lab.Stats();
        stats.Queued.ShouldBe(0);
        stats.Duplicated.ShouldBeGreaterThan(0, "the chaos really did duplicate webhooks");
        stats.Transfers.ShouldBe(payouts.Count, "the bank holds exactly one transfer per payout, never two");
        var bank = lab.Engine.Transfers().ToDictionary(t => t.Request.Reference);
        foreach (var payout in final)
        {
            var record = bank[payout.PayoutId.ToString("N")];
            var wallet = await lab.Wallet(payout.CustomerId);
            if (payout.Status == "Settled")
            {
                record.FinalStatus.ShouldBe(BankTransferStatus.Settled);
                wallet.BalanceMinor.ShouldBe(900_00);
            }
            else
            {
                record.FinalStatus.ShouldBe(BankTransferStatus.Failed);
                wallet.BalanceMinor.ShouldBe(1_000_00);
            }

            wallet.HeldMinor.ShouldBe(0);
        }

        var settled = final.Count(p => p.Status == "Settled");
        stats.Settled.ShouldBe(settled);
        stats.SettledMinor.ShouldBe(settled * 100_00L);
        var trial = await lab.Trial();
        trial.Balanced.ShouldBeTrue();
        trial.Balances.Single(b => b.Key.Contains(":clearing:")).Value.ShouldBe(-(customers.Count * 1_000_00L) + (settled * 100_00L));
    }

    [Fact]
    public async Task A_timeout_after_the_bank_did_the_work_never_creates_a_second_transfer()
    {
        await using var lab = new BankLab();
        await lab.Chaos(new ChaosSettings { TimeoutAfterRate = 1, SettleDelayMs = 3_600_000 });
        var customer = Guid.NewGuid();
        await lab.Fund(customer, 500_00);

        var payout = await lab.Request(customer, 200_00);
        payout.Status.ShouldBe("Requested");
        (await lab.Stats()).Transfers.ShouldBe(1);
        await lab.Chaos(new ChaosSettings { SettleDelayMs = 3_600_000 });
        await lab.Advance(payout.PayoutId);

        (await lab.Get(payout.PayoutId)).Status.ShouldBe("Submitted");
        (await lab.Stats()).Transfers.ShouldBe(1);
        (await lab.Wallet(customer)).HeldMinor.ShouldBe(200_00);
    }

    [Fact]
    public async Task A_bank_that_is_down_opens_the_breaker_and_the_ledger_stops_calling_it_then_recovers()
    {
        await using var lab = new BankLab(breakAfter: 3, breakSeconds: 1, retryAttempts: 5);
        await lab.Chaos(new ChaosSettings { FailBeforeRate = 1 });
        var customers = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToList();
        var payouts = new List<Guid>();
        foreach (var customer in customers)
        {
            await lab.Fund(customer, 500_00);
            payouts.Add((await lab.Request(customer, 100_00)).PayoutId);
        }

        (await lab.Stats()).Requests.ShouldBe(3, "after three failures the breaker opened and the bank was left alone");
        foreach (var customer in customers)
        {
            (await lab.Wallet(customer)).HeldMinor.ShouldBe(100_00);
        }

        await lab.Chaos(new ChaosSettings());
        await Task.Delay(TimeSpan.FromMilliseconds(1_300));
        foreach (var id in payouts)
        {
            await lab.Advance(id);
        }

        await lab.Flush();
        foreach (var id in payouts)
        {
            (await lab.Get(id)).Status.ShouldBe("Settled");
        }

        (await lab.Stats()).Transfers.ShouldBe(6);
    }

    private static async Task<HttpResponseMessage> Post(BankLab lab, string body, string? signature)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/bank") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (signature is not null)
        {
            request.Headers.Add(WebhookSignature.Header, signature);
        }

        return await lab.Ledger.SendAsync(request);
    }

    private static string EventBody(string reference, string type = BankEventTypes.Settled, long amount = 100_00) =>
        JsonSerializer.Serialize(new BankEvent("evt_x", type, reference, "tr_1", amount, "GBP", DateTimeOffset.UtcNow), BankJson.Options);

    [Fact]
    public async Task A_webhook_without_a_valid_signature_is_refused()
    {
        await using var lab = new BankLab();
        var body = EventBody(Guid.NewGuid().ToString("N"));

        (await Post(lab, body, null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Post(lab, body, WebhookSignature.Sign("another-secret", DateTimeOffset.UtcNow, body))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Post(lab, body, WebhookSignature.Sign(BankLab.Secret, DateTimeOffset.UtcNow.AddMinutes(-10), body))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Post(lab, body + " ", WebhookSignature.Sign(BankLab.Secret, DateTimeOffset.UtcNow, body))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_forged_settlement_moves_no_money()
    {
        await using var lab = new BankLab();
        await lab.Chaos(new ChaosSettings { SettleDelayMs = 3_600_000 });
        var customer = Guid.NewGuid();
        await lab.Fund(customer, 500_00);
        var payout = await lab.Request(customer, 200_00);
        var forged = EventBody(payout.PayoutId.ToString("N"), amount: 200_00);

        (await Post(lab, forged, "t=1,v1=00")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        (await lab.Get(payout.PayoutId)).Status.ShouldBe("Submitted");
        (await lab.Wallet(customer)).HeldMinor.ShouldBe(200_00);
    }

    [Fact]
    public async Task A_signed_webhook_for_an_unknown_payout_is_acknowledged_and_ignored()
    {
        await using var lab = new BankLab();
        var body = EventBody(Guid.NewGuid().ToString("N"));

        var response = await Post(lab, body, WebhookSignature.Sign(BankLab.Secret, DateTimeOffset.UtcNow, body));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("applied").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task A_signed_body_that_is_not_an_event_is_a_bad_request()
    {
        await using var lab = new BankLab();
        const string body = "{\"hello\":1}";

        (await Post(lab, body, WebhookSignature.Sign(BankLab.Secret, DateTimeOffset.UtcNow, body))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Without_a_configured_secret_webhooks_are_off_not_open()
    {
        await using var lab = new BankLab(webhookSecret: null);
        var body = EventBody(Guid.NewGuid().ToString("N"));

        (await Post(lab, body, WebhookSignature.Sign("", DateTimeOffset.UtcNow, body))).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task A_closed_destination_fails_the_payout_straight_away_and_returns_the_money()
    {
        await using var lab = new BankLab();
        var customer = Guid.NewGuid();
        await lab.Fund(customer, 500_00);

        var payout = await lab.Request(customer, 200_00, "closed-account-0001");

        payout.Status.ShouldBe("Failed");
        payout.FailureReason.ShouldBe("bank.destination_closed");
        (await lab.Wallet(customer)).BalanceMinor.ShouldBe(500_00);
    }
}
