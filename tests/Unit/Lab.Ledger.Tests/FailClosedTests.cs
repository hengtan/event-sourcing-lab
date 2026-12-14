using System.Net;
using System.Text;
using Lab.Banking;
using Lab.CardNetwork;
using Lab.EventSourcing;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Lab.SharedKernel;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Ledger.Tests;

/// <summary>
/// Every answer from a bank or a network that is not a definite outcome must leave the money where it was and open an ops item.
/// None of these may settle, release or silently drop anything.
/// </summary>
public class FailClosedPayoutTests
{
    private static RequestPayoutCommand Request(Guid customer, long amount) =>
        new(Harness.Tenant, customer, Harness.Ccy, amount, "GB29NWBK60161331926819", Guid.NewGuid().ToString());

    private static async Task<Payout> Load(Harness h, Guid id) =>
        (await h.Sp.GetRequiredService<IAggregateRepository<Payout, Guid>>().LoadAsync(id, default))!;

    private static Task<long> Hold(Harness h, Guid customer) => h.Journals.BalanceAsync(AccountCode.Hold(Harness.Tenant, customer, Harness.Ccy), default);

    private static async Task<IReadOnlyList<OpsItem>> Items(Harness h, string kind) =>
        (await h.Sp.GetRequiredService<IOpsStore>().ListAsync(Harness.Tenant, null, default)).Where(i => i.Kind == kind).ToList();

    private static async Task<(Harness H, Guid Customer, Guid Payout)> RequestWith(BankMode mode)
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        await h.Fund(customer, 500_00);
        h.Bank.Mode = mode;
        var id = (await h.Send<RequestPayoutCommand, Guid>(Request(customer, 200_00))).Value;
        return (h, customer, id);
    }

    [Theory]
    [InlineData(BankMode.TimeoutAfterSend)]
    [InlineData(BankMode.Garbage)]
    [InlineData(BankMode.UnknownStatus)]
    [InlineData(BankMode.WrongAmount)]
    public async Task An_answer_that_is_not_a_definite_outcome_keeps_the_money_held_and_opens_an_ops_item(BankMode mode)
    {
        var (h, customer, id) = await RequestWith(mode);

        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Requested);
        (await Hold(h, customer)).ShouldBe(200_00);
        (await h.Wallet(customer)).ShouldBe(300_00);
        var item = (await Items(h, BankOpsKinds.OutcomeUnknown)).ShouldHaveSingleItem();
        item.Subject.ShouldBe(id.ToString("N"));
        item.Status.ShouldBe(OpsStatus.Open);
        (await h.Balanced()).ShouldBeTrue();
    }

    [Theory]
    [InlineData(BankMode.Garbage)]
    [InlineData(BankMode.UnknownStatus)]
    [InlineData(BankMode.WrongAmount)]
    public async Task Advancing_into_an_unreadable_answer_reports_an_unknown_outcome_and_not_a_failure(BankMode mode)
    {
        var (h, customer, id) = await RequestWith(mode);

        var again = await h.Send<AdvancePayoutCommand, Unit>(new(id, Guid.NewGuid().ToString()));

        again.Error.Code.ShouldBe("payout.bank_outcome_unknown");
        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Requested);
        (await Hold(h, customer)).ShouldBe(200_00);
        (await Items(h, BankOpsKinds.OutcomeUnknown)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_timeout_after_send_converges_once_the_bank_answers_and_the_transfer_is_sent_once()
    {
        var (h, _, id) = await RequestWith(BankMode.TimeoutAfterSend);
        h.Bank.Mode = BankMode.Pending;

        (await h.Send<AdvancePayoutCommand, Unit>(new(id, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Submitted);
        h.Bank.Transfers.Count.ShouldBe(1);
        (await Items(h, BankOpsKinds.OutcomeUnknown)).ShouldHaveSingleItem().Status.ShouldBe(OpsStatus.Resolved);
    }

    [Fact]
    public async Task A_signed_webhook_of_an_unknown_type_moves_nothing_and_opens_an_ops_item()
    {
        var (h, customer, id) = await RequestWith(BankMode.Pending);

        var result = await h.Send<ApplyBankEventCommand, Unit>(new("transfer.returned", id.ToString("N"), "tr_1", 200_00, Harness.Ccy, Guid.NewGuid().ToString()));

        result.Error.Code.ShouldBe("payout.unknown_event_type");
        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Submitted);
        (await Hold(h, customer)).ShouldBe(200_00);
        (await Items(h, BankOpsKinds.EventUnapplied)).ShouldHaveSingleItem().Subject.ShouldBe($"{id:N}:transfer.returned");
    }

    [Fact]
    public async Task A_webhook_for_another_amount_moves_nothing_and_opens_an_ops_item()
    {
        var (h, customer, id) = await RequestWith(BankMode.Pending);

        var result = await h.Send<ApplyBankEventCommand, Unit>(new(BankEventTypes.Settled, id.ToString("N"), "tr_1", 199_00, Harness.Ccy, Guid.NewGuid().ToString()));

        result.Error.Code.ShouldBe("payout.amount_mismatch");
        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Submitted);
        (await Hold(h, customer)).ShouldBe(200_00);
        (await Items(h, BankOpsKinds.EventUnapplied)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_webhook_that_contradicts_the_book_opens_an_ops_item()
    {
        var (h, _, id) = await RequestWith(BankMode.Pending);
        (await h.Send<ApplyBankEventCommand, Unit>(new(BankEventTypes.Failed, id.ToString("N"), "tr_1", 200_00, Harness.Ccy, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        var result = await h.Send<ApplyBankEventCommand, Unit>(new(BankEventTypes.Settled, id.ToString("N"), "tr_1", 200_00, Harness.Ccy, Guid.NewGuid().ToString()));

        result.Error.Code.ShouldBe("payout.conflicting_outcome");
        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Failed);
        (await Items(h, BankOpsKinds.EventUnapplied)).ShouldHaveSingleItem().Detail.ShouldContain("payout.conflicting_outcome");
        (await h.Balanced()).ShouldBeTrue();
    }

    [Fact]
    public async Task A_definite_webhook_closes_the_unknown_outcome_item()
    {
        var (h, _, id) = await RequestWith(BankMode.TimeoutAfterSend);

        (await h.Send<ApplyBankEventCommand, Unit>(new(BankEventTypes.Settled, id.ToString("N"), "tr_1", 200_00, Harness.Ccy, Guid.NewGuid().ToString()))).IsSuccess.ShouldBeTrue();

        (await Load(h, id)).Status.ShouldBe(PayoutStatus.Settled);
        (await Items(h, BankOpsKinds.OutcomeUnknown)).ShouldHaveSingleItem().Status.ShouldBe(OpsStatus.Resolved);
    }
}

public class FailClosedReconciliationTests
{
    [Fact]
    public async Task An_unreadable_statement_compares_nothing_closes_nothing_and_opens_an_item()
    {
        var h = new Harness();
        var reconcile = h.Sp.GetRequiredService<ReconciliationService>();
        var ops = h.Sp.GetRequiredService<IOpsStore>();
        h.Bank.Extra.Add(new BankStatementLine(Guid.NewGuid().ToString("N"), "tr_x", 77_00, Harness.Ccy, DateTimeOffset.UnixEpoch));
        (await reconcile.RunAsync(Harness.Tenant, Harness.Ccy, default)).Opened.ShouldBe(1);
        h.Bank.Extra.Clear();
        h.Bank.Mode = BankMode.Garbage;

        await Should.ThrowAsync<BankOutcomeUnknownException>(() => reconcile.RunAsync(Harness.Tenant, Harness.Ccy, default));

        var open = await ops.ListAsync(Harness.Tenant, OpsStatus.Open, default);
        open.Select(i => i.Kind).Order(StringComparer.Ordinal).ShouldBe([nameof(DivergenceKind.UnknownAtLedger), BankOpsKinds.OutcomeUnknown]);

        h.Bank.Mode = BankMode.Pending;
        (await reconcile.RunAsync(Harness.Tenant, Harness.Ccy, default)).AutoResolved.ShouldBe(1);
        (await ops.ListAsync(Harness.Tenant, OpsStatus.Open, default)).ShouldBeEmpty();
    }
}

public class FailClosedCardNetworkTests
{
    private const string Token = "tok_visa_fail_closed";

    [Fact]
    public async Task A_reversal_before_its_authorization_is_parked_flagged_and_applied_when_the_authorization_arrives()
    {
        var h = new Harness();
        var customer = Guid.NewGuid();
        h.Sp.GetRequiredService<ICardDirectory>().ShouldBeOfType<InMemoryCardDirectory>().Register(Token, new CardHolder(Harness.Tenant, customer));
        await h.Fund(customer, 100_00);
        var processor = h.Sp.GetRequiredService<CardNetworkProcessor>();
        var auth = new CardNetworkSimulator().Authorize(Token, 40_00, Harness.Ccy, "coffee");
        var ops = h.Sp.GetRequiredService<IOpsStore>();

        (await processor.ApplyAsync(Harness.Tenant, new NetworkReversal(auth.NetworkRef), default)).ShouldBe(NetworkOutcome.Parked);
        (await ops.ListAsync(Harness.Tenant, OpsStatus.Open, default)).ShouldHaveSingleItem().Kind.ShouldBe(NetworkOpsKinds.OrphanReversal);

        (await processor.ApplyAsync(auth, default)).ShouldBe(NetworkOutcome.Applied);

        (await h.Wallet(customer)).ShouldBe(100_00);
        (await ops.ListAsync(Harness.Tenant, OpsStatus.Open, default)).ShouldBeEmpty();
        (await h.Balanced()).ShouldBeTrue();
    }
}

internal sealed class BankStub(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var (status, body) = respond(request);
        return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}

internal sealed class TimeoutAfterSendStub : HttpMessageHandler
{
    public int Sent { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Sent++;
        throw new TaskCanceledException("The request was sent and no answer came back in time.");
    }
}

public class FailClosedBankAdapterTests
{
    private static readonly BankTransferRequest Request = new("ref1", Harness.Tenant, Harness.Ccy, 200_00, "GB29NWBK60161331926819");

    private static IBankingProvider Adapter(string adapter, HttpMessageHandler handler)
    {
        var runtime = new BankProviderRuntime(
            new BankProviderSettings("test", adapter, new Uri("http://bank.test"), "key", TimeSpan.FromSeconds(1), 1, TimeSpan.FromMilliseconds(1), 5, TimeSpan.FromSeconds(30), 4, []),
            TimeProvider.System);
        return runtime.Create(new HttpClient(handler) { BaseAddress = new Uri("http://bank.test") });
    }

    private static IBankingProvider V1(HttpStatusCode status, string body) => Adapter(HttpBankingProvider.Adapter, new BankStub(_ => (status, body)));

    private static IBankingProvider V2(HttpStatusCode status, string body) => Adapter(PaymentsV2BankingProvider.Adapter, new BankStub(_ => (status, body)));

    [Theory]
    [InlineData("not json at all")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("""{"transferId":"tr_1","reference":"ref1","status":"reversed","amountMinor":20000,"currency":"GBP"}""")]
    public async Task A_success_with_a_garbage_body_is_an_unknown_outcome_on_the_transfers_protocol(string body)
    {
        var ex = await Should.ThrowAsync<BankOutcomeUnknownException>(() => V1(HttpStatusCode.OK, body).CreateTransferAsync(Request, default));

        ex.Reason.ShouldBe(BankOutcomeUnknownException.UnreadableBody);
    }

    [Fact]
    public async Task A_redirect_is_neither_a_success_nor_a_refusal()
    {
        var ex = await Should.ThrowAsync<BankOutcomeUnknownException>(() => V1(HttpStatusCode.Found, "{}").CreateTransferAsync(Request, default));

        ex.Reason.ShouldBe(BankOutcomeUnknownException.UnexpectedHttp);
    }

    [Fact]
    public async Task A_refusal_with_an_unreadable_body_is_still_a_refusal_and_not_a_crash()
    {
        var ex = await Should.ThrowAsync<BankRejectedException>(() => V1(HttpStatusCode.BadRequest, "<html>oops</html>").CreateTransferAsync(Request, default));

        ex.Code.ShouldBe("bank.http_400");
    }

    [Fact]
    public async Task A_timeout_after_the_request_went_out_is_unavailable_and_never_a_refusal()
    {
        var stub = new TimeoutAfterSendStub();

        await Should.ThrowAsync<BankUnavailableException>(() => Adapter(HttpBankingProvider.Adapter, stub).CreateTransferAsync(Request, default));

        stub.Sent.ShouldBe(1);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("not json")]
    public async Task A_statement_without_a_readable_body_is_an_unknown_outcome_and_never_an_empty_statement(string body)
    {
        await Should.ThrowAsync<BankOutcomeUnknownException>(() => V1(HttpStatusCode.OK, body).GetStatementAsync(default));
    }

    [Fact]
    public async Task An_unknown_payment_state_is_an_unknown_outcome_on_the_payments_protocol()
    {
        var ex = await Should.ThrowAsync<BankOutcomeUnknownException>(() => V2(HttpStatusCode.OK,
            """{"paymentId":"p1","clientReference":"ref1","state":"on_hold","amount":{"minor":20000,"currency":"GBP"}}""").CreateTransferAsync(Request, default));

        ex.Reason.ShouldBe(BankOutcomeUnknownException.UnknownStatus);
    }

    [Theory]
    [InlineData("""{"paymentId":"p1","clientReference":"ref1","state":"booked"}""")]
    [InlineData("""{"paymentId":"p1","clientReference":"ref1","amount":{"minor":20000,"currency":"GBP"}}""")]
    [InlineData("{")]
    public async Task A_payment_without_a_state_or_an_amount_is_an_unknown_outcome(string body)
    {
        await Should.ThrowAsync<BankOutcomeUnknownException>(() => V2(HttpStatusCode.Created, body).CreateTransferAsync(Request, default));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"entries":[{"paymentId":"p1","bookedAt":"2026-01-05T09:00:00Z"}]}""")]
    public async Task A_payments_statement_without_entries_is_an_unknown_outcome(string body)
    {
        await Should.ThrowAsync<BankOutcomeUnknownException>(() => V2(HttpStatusCode.OK, body).GetStatementAsync(default));
    }
}
