using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Banking;
using Lab.Resilience;

namespace Lab.Ledger.Infrastructure;

/// <summary>
/// What every HTTP bank adapter shares: a dropped connection, a timeout, a 5xx, a 408 or a 429 is transient and becomes
/// <see cref="BankUnavailableException"/>; an open breaker is the same thing from the caller's side. A 4xx is left to the adapter to read
/// as a refusal. Anything else (a 1xx or a 3xx) and any success body that does not parse is <see cref="BankOutcomeUnknownException"/>.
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

        var status = (int)response.StatusCode;
        if (status >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
        {
            response.Dispose();
            throw new BankUnavailableException($"The bank answered {status}.");
        }

        if (status is < 200 or (>= 300 and < 400))
        {
            response.Dispose();
            throw new BankOutcomeUnknownException(BankOutcomeUnknownException.UnexpectedHttp, $"The bank answered {status}, which is neither a success nor a refusal.");
        }

        return response;
    }

    /// <summary>Reads a success body. An empty body, a body that is not JSON, or one that does not fit the shape is an unknown outcome, never a default value.</summary>
    public static async Task<T> ReadAsync<T>(HttpResponseMessage response, JsonSerializerOptions options, CancellationToken ct)
        where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(options, ct)
                ?? throw new BankOutcomeUnknownException(BankOutcomeUnknownException.UnreadableBody, "The bank answered with an empty body.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new BankOutcomeUnknownException(BankOutcomeUnknownException.UnreadableBody, "The bank answered with a body that could not be read.", ex);
        }
    }
}
