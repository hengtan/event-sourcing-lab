using System.Net;
using Lab.Banking;
using Lab.Resilience;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// What every HTTP bank adapter shares: a dropped connection, a timeout, a 5xx, a 408 or a 429 is transient and becomes
/// <see cref="BankUnavailableException"/>; an open breaker is the same thing from the caller's side. Any other 4xx is left to the adapter to read.
/// </summary>
public static class BankHttp
{
    public static bool IsTransient(Exception ex) => ex is BankUnavailableException;

    public static async Task<T> GuardAsync<T>(ResiliencePipeline pipeline, Func<CancellationToken, Task<T>> call, CancellationToken ct)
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

    public static async Task<HttpResponseMessage> SendAsync(Func<Task<HttpResponseMessage>> send, CancellationToken ct)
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

        if ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new BankUnavailableException($"The bank answered {status}.");
        }

        return response;
    }
}
