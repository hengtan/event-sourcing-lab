using System.Net.Http.Json;
using System.Text.Json;
using Lab.Accounts.Contracts;
using Lab.SharedKernel;
using Lab.Transfers.Application;

namespace Lab.Transfers.Host;

/// <summary>
/// The only place the orchestrator knows how Accounts speaks. A refusal from Accounts is a business outcome the saga can compensate;
/// an outage, or a write that lost an optimistic race on the account, is an exception, which the orchestrator retries. Mixing the two is how a saga refunds money that never left.
/// </summary>
public sealed class HttpAccountsGateway(HttpClient http) : IAccountsGateway
{
    private const string ConcurrencyConflictCode = "aggregate.concurrency";

    public Task<Result> DebitAsync(Guid accountId, Guid destinationAccountId, decimal amount, string reference, CancellationToken ct) =>
        PostAsync($"/accounts/{accountId}/transfers-out", new TransferOutRequest(destinationAccountId, amount, reference), reference, ct);

    public Task<Result> CreditAsync(Guid accountId, decimal amount, string reference, CancellationToken ct, Guid? counterpartyAccountId = null) =>
        PostAsync($"/accounts/{accountId}/deposits", new MoneyRequest(amount, reference, counterpartyAccountId), reference, ct);

    private async Task<Result> PostAsync<TBody>(string url, TBody body, string idempotencyKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        using var response = await http.SendAsync(request, ct);
        if (response.IsSuccessStatusCode)
        {
            return Result.Success();
        }

        var status = (int)response.StatusCode;
        if (status >= 500 || status is 408 or 429)
        {
            throw new HttpRequestException($"Accounts answered {status} for {url}.");
        }

        var (code, detail) = await ReadProblemAsync(response, ct);
        if (code == ConcurrencyConflictCode)
        {
            throw new HttpRequestException($"Accounts reported a concurrent change for {url}; the same reference is safe to retry.");
        }

        return status == 404 ? Error.NotFound(code, detail) : Error.BusinessRule(code, detail);
    }

    private static async Task<(string Code, string Detail)> ReadProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            return (
                problem.TryGetProperty("title", out var title) ? title.GetString() ?? "accounts.refused" : "accounts.refused",
                problem.TryGetProperty("detail", out var detail) ? detail.GetString() ?? string.Empty : string.Empty);
        }
        catch (JsonException)
        {
            return ("accounts.refused", $"Accounts answered {(int)response.StatusCode}.");
        }
    }
}
