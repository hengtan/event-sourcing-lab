using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.Accounts.Contracts;
using Lab.SharedKernel;
using Lab.Transfers.Application;

namespace Lab.Transfers.Host;

/// <summary>
/// Reads an account from Accounts with the service token of the tenant in <see cref="TenantContext"/>. It never writes. An account Accounts
/// does not show is NotFound, one it refuses to show is Forbidden, and anything else that is not an answer is Unavailable with a Retry-After,
/// so the caller can repeat the request instead of starting a transfer whose money could not be counted.
/// </summary>
public sealed class HttpAccountDirectory(HttpClient http) : IAccountDirectory
{
    public static readonly Error AccountUnavailable =
        Error.Unavailable("accounts.unavailable", "The source account could not be checked.") with { RetryAfter = TimeSpan.FromSeconds(1) };

    public async Task<Result<string>> CurrencyOfAsync(Guid accountId, CancellationToken ct)
    {
        HttpResponseMessage sent;
        try
        {
            sent = await http.GetAsync($"/accounts/{accountId}/ledger", ct);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            return AccountUnavailable;
        }

        using var response = sent;
        switch (response.StatusCode)
        {
            case HttpStatusCode.NotFound:
                return Error.NotFound("account.not_found", $"Account '{accountId}' was not found.");
            case HttpStatusCode.Forbidden:
                return Error.Forbidden("transfer.forbidden", "The source account belongs to another customer.");
        }

        if (!response.IsSuccessStatusCode)
        {
            return AccountUnavailable;
        }

        return await ReadCurrencyAsync(response, ct) is { } currency ? currency : AccountUnavailable;
    }

    /// <summary>The currency in an account answer, or null when the body is not one.</summary>
    public static async Task<string?> ReadCurrencyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<AccountResponse>(ct) is { Currency: { Length: > 0 } currency } ? currency : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }
}
