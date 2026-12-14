using System.Net;
using System.Net.Http.Json;
using Lab.SharedKernel;
using Lab.TestSupport;
using Lab.Transfers.Application;
using Lab.Transfers.Contracts;

namespace Lab.Transfers.IntegrationTests;

public class TransferOrchestrationTests
{
    private sealed class BlockedCreditGateway(IAccountsGateway inner) : IAccountsGateway
    {
        public Task<Result> DebitAsync(Guid accountId, Guid destinationAccountId, decimal amount, string reference, CancellationToken ct) =>
            inner.DebitAsync(accountId, destinationAccountId, amount, reference, ct);

        public async Task<Result> CreditAsync(Guid accountId, decimal amount, string reference, CancellationToken ct, Guid? counterpartyAccountId = null)
        {
            if (reference.EndsWith(":credit", StringComparison.Ordinal))
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            return await inner.CreditAsync(accountId, amount, reference, ct, counterpartyAccountId);
        }
    }

    private sealed class SlowGateway(IAccountsGateway inner, TimeSpan delay) : IAccountsGateway
    {
        public async Task<Result> DebitAsync(Guid accountId, Guid destinationAccountId, decimal amount, string reference, CancellationToken ct)
        {
            await Task.Delay(delay, ct);
            return await inner.DebitAsync(accountId, destinationAccountId, amount, reference, ct);
        }

        public async Task<Result> CreditAsync(Guid accountId, decimal amount, string reference, CancellationToken ct, Guid? counterpartyAccountId = null)
        {
            await Task.Delay(delay, ct);
            return await inner.CreditAsync(accountId, amount, reference, ct, counterpartyAccountId);
        }
    }

    private sealed class FlakyDebitGateway(IAccountsGateway inner, int failures) : IAccountsGateway
    {
        private int _failed;

        public Task<Result> DebitAsync(Guid accountId, Guid destinationAccountId, decimal amount, string reference, CancellationToken ct) =>
            Interlocked.Increment(ref _failed) <= failures
                ? throw new HttpRequestException("Accounts is unreachable")
                : inner.DebitAsync(accountId, destinationAccountId, amount, reference, ct);

        public Task<Result> CreditAsync(Guid accountId, decimal amount, string reference, CancellationToken ct, Guid? counterpartyAccountId = null) =>
            inner.CreditAsync(accountId, amount, reference, ct, counterpartyAccountId);
    }

    private static Task<TransferResponse> InTerminalAsync(TransferHarness harness, Guid id) =>
        Eventually.AsyncValue(async () =>
            await harness.TransferAsync(id) is { Status: "Completed" or "Compensated" or "NeedsAttention" } t ? t : null, TimeSpan.FromSeconds(30));

    [RequiresInfraFact(5432)]
    public async Task A_transfer_debits_the_source_credits_the_destination_and_notifies()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync();
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);

        var id = await harness.StartTransferAsync(from, to, 300m);

        var transfer = await InTerminalAsync(harness, id);
        transfer.Status.ShouldBe("Completed");
        transfer.History.ShouldBe(
            ["debit-source:done", "credit-destination:done", "notify-participants:done", "completed"]);
        (await harness.LedgerAsync(from)).Balance.ShouldBe(700m);
        (await harness.LedgerAsync(to)).Balance.ShouldBe(300m);
        (await harness.CountAsync("transfer_notifications")).ShouldBe(1);
    }

    [RequiresInfraFact(5432)]
    public async Task Insufficient_funds_is_refused_by_the_first_step_so_there_is_nothing_to_undo()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync();
        var from = await harness.OpenAccountAsync(100m);
        var to = await harness.OpenAccountAsync(0m);

        var id = await harness.StartTransferAsync(from, to, 500m);

        var transfer = await InTerminalAsync(harness, id);
        transfer.Status.ShouldBe("Compensated");
        transfer.FailureReason.ShouldNotBeNullOrWhiteSpace();
        transfer.History.ShouldBe(["debit-source:failed", "compensated"]);
        (await harness.LedgerAsync(from)).Balance.ShouldBe(100m);
        (await harness.LedgerAsync(to)).Balance.ShouldBe(0m);
    }

    [RequiresInfraFact(5432)]
    public async Task A_transfer_between_currencies_is_refused_by_the_first_step_and_no_money_moves()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync();
        var from = await harness.OpenAccountAsync(100m, "BRL");
        var to = await harness.OpenAccountAsync(1_000m, "JPY");

        var id = await harness.StartTransferAsync(from, to, 10m);

        var transfer = await InTerminalAsync(harness, id);
        transfer.Status.ShouldBe("Compensated");
        transfer.History.ShouldBe(["debit-source:failed", "compensated"]);
        transfer.FailureReason.ShouldNotBeNull().ShouldContain("currenc", Case.Insensitive);
        (await harness.LedgerAsync(from)).Balance.ShouldBe(100m);
        (await harness.LedgerAsync(from)).Version.ShouldBe(1);
        (await harness.LedgerAsync(to)).Balance.ShouldBe(1_000m);
    }

    [RequiresInfraFact(5432)]
    public async Task An_amount_finer_than_a_cent_is_refused_by_the_first_step_and_no_money_moves()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync();
        var from = await harness.OpenAccountAsync(100m);
        var to = await harness.OpenAccountAsync(0m);

        var id = await harness.StartTransferAsync(from, to, 10.005m);

        var transfer = await InTerminalAsync(harness, id);
        transfer.Status.ShouldBe("Compensated");
        transfer.History.ShouldBe(["debit-source:failed", "compensated"]);
        (await harness.LedgerAsync(from)).Balance.ShouldBe(100m);
        (await harness.LedgerAsync(to)).Balance.ShouldBe(0m);
    }

    [RequiresInfraFact(5432)]
    public async Task A_missing_destination_fails_the_pivot_and_the_debit_is_really_refunded()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync();
        var from = await harness.OpenAccountAsync(1_000m);

        var id = await harness.StartTransferAsync(from, Guid.NewGuid(), 300m);

        var transfer = await InTerminalAsync(harness, id);
        transfer.Status.ShouldBe("Compensated");
        transfer.History.ShouldBe(["debit-source:done", "credit-destination:failed", "debit-source:compensated", "compensated"]);
        var source = await harness.LedgerAsync(from);
        source.Balance.ShouldBe(1_000m);
        source.Version.ShouldBe(3);
        (await harness.CountAsync("transfer_notifications")).ShouldBe(0);
    }

    [RequiresInfraFact(5432)]
    public async Task Killing_the_service_mid_saga_and_restarting_it_finishes_the_transfer_without_debiting_twice()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(real => new BlockedCreditGateway(real));
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);

        var id = await harness.StartTransferAsync(from, to, 300m);
        await Eventually.AsyncValue(async () =>
            await harness.TransferAsync(id) is { } t && t.History.Contains("debit-source:done") ? t : null, TimeSpan.FromSeconds(20));
        (await harness.LedgerAsync(from)).Balance.ShouldBe(700m);
        (await harness.LedgerAsync(to)).Balance.ShouldBe(0m);

        await harness.StopTransfersAsync();
        await harness.StartTransfersAsync();

        var transfer = await InTerminalAsync(harness, id);
        transfer.Status.ShouldBe("Completed");
        (await harness.LedgerAsync(from)).Balance.ShouldBe(700m);
        (await harness.LedgerAsync(to)).Balance.ShouldBe(300m);
    }

    [RequiresInfraFact(5432)]
    public async Task An_unreachable_accounts_service_is_retried_and_the_debit_still_happens_once()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(real => new FlakyDebitGateway(real, failures: 2));
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);

        var id = await harness.StartTransferAsync(from, to, 300m);

        (await InTerminalAsync(harness, id)).Status.ShouldBe("Completed");
        (await harness.LedgerAsync(from)).Balance.ShouldBe(700m);
    }

    [RequiresInfraFact(5432)]
    public async Task Repeating_the_request_with_the_same_key_is_the_same_transfer()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync();
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);
        var key = Guid.NewGuid();

        var id = await harness.StartTransferAsync(from, to, 300m, key);
        (await harness.StartTransferAsync(from, to, 300m, key)).ShouldBe(id);

        (await InTerminalAsync(harness, id)).Status.ShouldBe("Completed");
        (await harness.LedgerAsync(from)).Balance.ShouldBe(700m);
        (await harness.CountAsync("sagas")).ShouldBe(1);
    }

    [RequiresInfraFact(5432)]
    public async Task The_correlation_id_of_the_request_reaches_the_saga_and_the_events_written_by_the_accounts_service()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync();
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);

        var id = await harness.StartTransferAsync(from, to, 250m, correlationId: "corr-transfer-1");
        (await InTerminalAsync(harness, id)).Status.ShouldBe("Completed");

        (await harness.SagaCorrelationAsync(id)).ShouldBe("corr-transfer-1");
        var source = await harness.AccountEventsAsync(from);
        var destination = await harness.AccountEventsAsync(to);
        source[^1].Metadata.CorrelationId.ShouldBe("corr-transfer-1");
        destination[^1].Metadata.CorrelationId.ShouldBe("corr-transfer-1");
        source.Count(e => e.Metadata.CorrelationId == "corr-transfer-1").ShouldBe(1);
        destination.Count(e => e.Metadata.CorrelationId == "corr-transfer-1").ShouldBe(1);
    }

    [RequiresInfraFact(5432)]
    public async Task The_transfers_and_accounts_services_can_be_called_from_the_browser_origin_of_the_front()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync();

        await FrontContract.AssertBrowserCanCallAsync(harness.Transfers, "transfers");
        await FrontContract.AssertBrowserCanCallAsync(harness.Accounts, "accounts");
    }

    [RequiresInfraFact(5432)]
    public async Task Past_the_cap_on_open_transfers_a_new_one_is_refused_with_503_and_a_repeated_key_still_returns_the_original()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(real => new BlockedCreditGateway(real), new Dictionary<string, string?>
        {
            ["Transfers:Admission:MaxInFlight"] = "2",
            ["Transfers:Admission:MaxInFlightPerTenant"] = "0",
            ["Transfers:Admission:RetryAfterSeconds"] = "9",
        });
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);
        var first = Guid.NewGuid();
        var original = await harness.PostTransferAsync(from, to, 10m, first);
        original.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var firstId = (await original.Content.ReadFromJsonAsync<TransferResponse>())!.TransferId;
        (await harness.PostTransferAsync(from, to, 10m, Guid.NewGuid())).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var refused = await harness.PostTransferAsync(from, to, 10m, Guid.NewGuid());

        refused.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        refused.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(9));
        refused.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        (await refused.Content.ReadAsStringAsync()).ShouldContain("service_saturated");
        (await harness.CountAsync("sagas")).ShouldBe(2);

        var repeated = await harness.PostTransferAsync(from, to, 10m, first);

        repeated.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await repeated.Content.ReadFromJsonAsync<TransferResponse>())!.TransferId.ShouldBe(firstId);
    }

    [RequiresInfraFact(5432)]
    public async Task A_transfer_finishing_frees_a_place_under_the_cap()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(extra: new Dictionary<string, string?> { ["Transfers:Admission:MaxInFlight"] = "1" });
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);

        var first = await harness.StartTransferAsync(from, to, 10m);
        (await InTerminalAsync(harness, first)).Status.ShouldBe("Completed");

        (await harness.PostTransferAsync(from, to, 10m, Guid.NewGuid())).StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    [RequiresInfraFact(5432)]
    public async Task Many_transfers_from_the_same_account_run_in_parallel_and_all_complete_with_the_exact_balance()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(extra: new Dictionary<string, string?> { ["Transfers:RunnerConcurrency"] = "16" });
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);

        var ids = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => harness.StartTransferAsync(from, to, 5m)));

        foreach (var id in ids)
        {
            (await InTerminalAsync(harness, id)).Status.ShouldBe("Completed");
        }

        (await harness.LedgerAsync(from)).Balance.ShouldBe(880m);
        (await harness.LedgerAsync(to)).Balance.ShouldBe(120m);
    }

    [RequiresInfraFact(5432)]
    public async Task The_runner_drives_sagas_in_parallel_instead_of_one_after_the_other()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(real => new SlowGateway(real, TimeSpan.FromMilliseconds(250)), new Dictionary<string, string?> { ["Transfers:RunnerConcurrency"] = "24" });
        var accounts = await Task.WhenAll(Enumerable.Range(0, 24).Select(async _ => (From: await harness.OpenAccountAsync(100m), To: await harness.OpenAccountAsync(0m))));

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var ids = await Task.WhenAll(accounts.Select(a => harness.StartTransferAsync(a.From, a.To, 1m)));
        foreach (var id in ids)
        {
            (await InTerminalAsync(harness, id)).Status.ShouldBe("Completed");
        }

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(8));
    }
}
