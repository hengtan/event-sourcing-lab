using System.Net;
using System.Net.Http.Json;
using Lab.Banking;
using Lab.Resilience;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// Talks to a bank over HTTP. Every call goes through a retry with backoff and a circuit breaker. A 5xx, a timeout or a dropped connection is
/// transient (the request may even have been processed, which is why the reference is the idempotency key); a 4xx is the bank refusing for good.
/// </summary>
public sealed class HttpBankingProvider(HttpClient http, ResiliencePipeline pipeline) : IBankingProvider
{
    public static bool IsTransient(Exception ex) => ex is BankUnavailableException;

    public Task<BankTransfer> CreateTransferAsync(BankTransferRequest request, CancellationToken ct) =>
        Guarded(token => CallAsync(() => http.PostAsJsonAsync("/transfers", request, BankJson.Options, token), token), ct);

    public async Task<BankTransfer?> GetTransferAsync(string reference, CancellationToken ct)
    {
        try
        {
            return await Guarded(token => CallAsync(() => http.GetAsync($"/transfers/{Uri.EscapeDataString(reference)}", token), token), ct);
        }
        catch (BankRejectedException rejected) when (rejected.Code == "bank.not_found")
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<BankStatementLine>> GetStatementAsync(CancellationToken ct)
    {
        try
        {
            return await pipeline.ExecuteAsync(async token =>
            {
                HttpResponseMessage response;
                try
                {
                    response = await http.GetAsync("/statement", token);
                }
                catch (HttpRequestException ex)
                {
                    throw new BankUnavailableException("The bank could not be reached.", ex);
                }
                catch (TaskCanceledException ex) when (!token.IsCancellationRequested)
                {
                    throw new BankUnavailableException("The bank did not answer in time.", ex);
                }

                using (response)
                {
                    if ((int)response.StatusCode >= 500)
                    {
                        throw new BankUnavailableException($"The bank answered {(int)response.StatusCode}.");
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        throw new BankRejectedException($"bank.http_{(int)response.StatusCode}", $"The bank refused the request ({(int)response.StatusCode}).");
                    }

                    return (IReadOnlyList<BankStatementLine>)(await response.Content.ReadFromJsonAsync<List<BankStatementLine>>(BankJson.Options, token) ?? []);
                }
            }, ct);
        }
        catch (BrokenCircuitException open)
        {
            throw new BankUnavailableException(open.Message, open);
        }
    }

    private async Task<BankTransfer> Guarded(Func<CancellationToken, Task<BankTransfer>> call, CancellationToken ct)
    {
        try
        {
            return await pipeline.ExecuteAsync(call, ct);
        }
        catch (BrokenCircuitException open)
        {
            throw new BankUnavailableException(open.Message, open);
        }
    }

    private static async Task<BankTransfer> CallAsync(Func<Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await send();
        }
        catch (HttpRequestException ex)
        {
            throw new BankUnavailableException("The bank could not be reached.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new BankUnavailableException("The bank did not answer in time.", ex);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                return (await response.Content.ReadFromJsonAsync<BankTransfer>(BankJson.Options, ct))!;
            }

            if ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
            {
                throw new BankUnavailableException($"The bank answered {(int)response.StatusCode}.");
            }

            var problem = await response.Content.ReadFromJsonAsync<BankProblem>(BankJson.Options, ct);
            throw new BankRejectedException(problem?.Code ?? $"bank.http_{(int)response.StatusCode}", $"The bank refused the request ({(int)response.StatusCode}).");
        }
    }

    private sealed record BankProblem(string? Code);
}

/// <summary>Used when no bank is configured: nothing is sent and every payout stays requested, with the money safely held.</summary>
public sealed class UnconfiguredBankingProvider : IBankingProvider
{
    public Task<BankTransfer> CreateTransferAsync(BankTransferRequest request, CancellationToken ct) =>
        throw new BankUnavailableException("No bank is configured (Bank:BaseUrl).");

    public Task<BankTransfer?> GetTransferAsync(string reference, CancellationToken ct) =>
        throw new BankUnavailableException("No bank is configured (Bank:BaseUrl).");

    public Task<IReadOnlyList<BankStatementLine>> GetStatementAsync(CancellationToken ct) =>
        throw new BankUnavailableException("No bank is configured (Bank:BaseUrl).");
}
