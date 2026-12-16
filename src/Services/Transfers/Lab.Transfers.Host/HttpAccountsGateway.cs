using System.Net.Http.Json;
using System.Text.Json;
using Lab.Accounts.Contracts;
using Lab.SharedKernel;
using Lab.Transfers.Application;

namespace Lab.Transfers.Host;

/// <summary>
/// The only place the orchestrator knows how Accounts speaks. A refusal from Accounts is a business outcome the saga can compensate;
/// an outage, or a write that lost an optimistic race on the account, is an exception, which the orchestrator retries. Mixing the two is how a saga refunds money that never left.
/// A timeout after the request went out, a write still running under the same Idempotency-Key, and an HTTP status that is neither success
/// nor refusal are all "we do not know yet": exceptions too, so the saga retries with the same reference and parks in NeedsAttention when it runs out.
/// </summary>
public sealed class HttpAccountsGateway(HttpClient http) : IAccountsGateway
{
    private const string ConcurrencyConflictCode = "aggregate.concurrency";
    private const string InProgressCode = "idempotency.in_progress";
    private const string RefusedCode = "accounts.refused";

    public Task<Result> DebitAsync(Guid accountId, Guid destinationAccountId, decimal amount, string reference, CancellationToken ct) =>
        PostAsync($"/accounts/{accountId}/transfers-out", new TransferOutRequest(destinationAccountId, amount, reference), reference, ct);

    public Task<Result> CreditAsync(Guid accountId, decimal amount, string reference, CancellationToken ct, Guid? counterpartyAccountId = null) =>
        PostAsync($"/accounts/{accountId}/deposits", new MoneyRequest(amount, reference, counterpartyAccountId), reference, ct);

    private async Task<Result> PostAsync<TBody>(string url, TBody body, string idempotencyKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        HttpResponseMessage sent;
        try
        {
            sent = await http.SendAsync(request, ct);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            LabMetrics.ExternalOutcomeUnknown("accounts", "unavailable");
            throw new HttpRequestException($"Accounts did not answer in time for {url}; the write may have landed, so only the same reference may retry it.", ex);
        }

        using var response = sent;
        if (response.IsSuccessStatusCode)
        {
            return Result.Success();
        }

        var status = (int)response.StatusCode;
        if (status >= 500 || status is 408 or 429)
        {
            throw new HttpRequestException($"Accounts answered {status} for {url}.");
        }

        if (status < 400)
        {
            LabMetrics.ExternalOutcomeUnknown("accounts", "unexpected_http");
            throw new HttpRequestException($"Accounts answered {status} for {url}, which is neither a success nor a refusal.");
        }

        var (code, detail) = await ReadProblemAsync(response, ct);
        if (code == ConcurrencyConflictCode)
        {
            throw new HttpRequestException($"Accounts reported a concurrent change for {url}; the same reference is safe to retry.");
        }

        if (code == InProgressCode)
        {
            throw new HttpRequestException($"Accounts is still running a write with the same reference for {url}; its outcome is not known yet.");
        }

        return status == 404 ? Error.NotFound(code, detail) : Error.BusinessRule(code, detail);
    }

    private static async Task<(string Code, string Detail)> ReadProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            return (
                problem.TryGetProperty("title", out var title) ? title.GetString() ?? RefusedCode : RefusedCode,
                problem.TryGetProperty("detail", out var detail) ? detail.GetString() ?? string.Empty : string.Empty);
        }
        catch (JsonException)
        {
            return (RefusedCode, $"Accounts answered {(int)response.StatusCode}.");
        }
    }
}
