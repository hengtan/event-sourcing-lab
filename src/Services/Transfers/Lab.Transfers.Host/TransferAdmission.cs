using Lab.Sagas;
using Lab.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Lab.Transfers.Host;

public sealed record TransferAdmissionSettings(int MaxInFlight, int MaxInFlightPerTenant, int RetryAfterSeconds)
{
    public bool Enabled => MaxInFlight > 0 || MaxInFlightPerTenant > 0;

    public static TransferAdmissionSettings From(IConfiguration configuration)
    {
        var settings = new TransferAdmissionSettings(
            configuration.GetValue("Transfers:Admission:MaxInFlight", 5000),
            configuration.GetValue("Transfers:Admission:MaxInFlightPerTenant", 2000),
            configuration.GetValue("Transfers:Admission:RetryAfterSeconds", 5));
        if (settings.MaxInFlight < 0 || settings.MaxInFlightPerTenant < 0 || settings.RetryAfterSeconds < 1)
        {
            throw new InvalidOperationException("Transfers:Admission needs MaxInFlight >= 0, MaxInFlightPerTenant >= 0 and RetryAfterSeconds >= 1. Zero turns a cap off.");
        }

        return settings;
    }
}

/// <summary>
/// Backpressure for starting transfers. The runner finishes sagas at a bounded rate, so accepting without limit only builds a backlog nobody can drain.
/// Past the cap on open sagas, globally or for one tenant, a new transfer is refused with a 503 and Retry-After. Nothing is stored, so the same key can be retried.
/// A key that was already accepted is never refused: repeating it returns the original transfer.
/// </summary>
public sealed class TransferAdmission(TransferAdmissionSettings settings, ISagaStateStore store)
{
    public const string FullDetail = "Too many transfers are in flight. Nothing was started, so the same Idempotency-Key can be retried after the time in the Retry-After header.";

    public async Task<IResult?> RefuseAsync(Guid transferId, string tenantId, CancellationToken ct)
    {
        if (!settings.Enabled || await store.LoadAsync(transferId, ct) is not null)
        {
            return null;
        }

        var full = (settings.MaxInFlight > 0 && await store.CountOpenAsync(null, settings.MaxInFlight, ct) >= settings.MaxInFlight)
            || (settings.MaxInFlightPerTenant > 0 && await store.CountOpenAsync(tenantId, settings.MaxInFlightPerTenant, ct) >= settings.MaxInFlightPerTenant);
        return full
            ? LabRateLimiting.Retryable(StatusCodes.Status503ServiceUnavailable, WriteCapacity.SaturatedCode, FullDetail, settings.RetryAfterSeconds)
            : null;
    }
}
