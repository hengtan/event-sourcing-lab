using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Lab.Application;
using Lab.CardNetwork;
using Lab.EventSourcing;
using Lab.Ledger.Domain;
using Lab.SharedKernel;

namespace Lab.Ledger.Application;

public sealed record CardHolder(string TenantId, Guid CustomerId);

public interface ICardDirectory
{
    Task<CardHolder?> ResolveAsync(string cardToken, CancellationToken ct);
}

public sealed class InMemoryCardDirectory : ICardDirectory
{
    private readonly ConcurrentDictionary<string, CardHolder> _holders = new(StringComparer.Ordinal);

    public void Register(string cardToken, CardHolder holder) => _holders[cardToken] = holder;

    public Task<CardHolder?> ResolveAsync(string cardToken, CancellationToken ct) =>
        Task.FromResult(_holders.TryGetValue(cardToken, out var holder) ? holder : null);
}

public sealed class ParkedClearings
{
    private readonly ConcurrentDictionary<string, NetworkClearing> _byRef = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, NetworkReversal> _reversals = new(StringComparer.Ordinal);

    public void Park(NetworkClearing clearing) => _byRef[clearing.NetworkRef] = clearing;

    public bool TryTake(string networkRef, out NetworkClearing? clearing) => _byRef.TryRemove(networkRef, out clearing);

    public void Park(NetworkReversal reversal) => _reversals[reversal.NetworkRef] = reversal;

    public bool TryTakeReversal(string networkRef) => _reversals.TryRemove(networkRef, out _);
}

public enum NetworkOutcome
{
    Applied,
    Duplicate,
    Parked,
    Declined,
    Ignored,
    Flagged,
}

public static class NetworkOpsKinds
{
    public const string OrphanClearing = "card.orphan_clearing";
    public const string ClearingOverTolerance = "card.clearing_over_tolerance";
    public const string ConflictingClearing = "card.conflicting_clearing";
    public const string ClearingAfterReversal = "card.clearing_after_reversal";
    public const string SettlementMismatch = "card.settlement_mismatch";
    public const string SettlementBatchTotal = "card.settlement_batch_total";
    public const string OrphanReversal = "card.orphan_reversal";
    public const string Unapplied = "card.unapplied";
}

public sealed class CardNetworkProcessor(
    ICommandHandler<AuthorizeCardCommand, Guid> authorize,
    ICommandHandler<CaptureCardCommand, Unit> capture,
    ICommandHandler<SettleCardCommand, Unit> settle,
    ICommandHandler<ReverseCardCommand, Unit> reverse,
    IAggregateRepository<CardPayment, Guid> payments,
    ICardDirectory directory,
    ParkedClearings parked,
    OpsService ops)
{
    private static readonly IReadOnlySet<string> ParkKinds = new HashSet<string>(StringComparer.Ordinal) { NetworkOpsKinds.OrphanClearing };

    public static Guid PaymentIdFor(string tenantId, string networkRef)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{tenantId}|{networkRef}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    public async Task<NetworkOutcome> ApplyAsync(NetworkAuthorization message, CancellationToken ct)
    {
        var holder = await directory.ResolveAsync(message.CardToken, ct);
        if (holder is null)
        {
            return NetworkOutcome.Declined;
        }

        var paymentId = PaymentIdFor(holder.TenantId, message.NetworkRef);
        if (await payments.LoadAsync(paymentId, ct) is not null)
        {
            return NetworkOutcome.Duplicate;
        }

        var result = await authorize.HandleAsync(
            new AuthorizeCardCommand(holder.TenantId, holder.CustomerId, message.Currency, message.AmountMinor, message.Merchant, $"net:auth:{message.NetworkRef}", paymentId), ct);
        if (result.IsFailure)
        {
            return NetworkOutcome.Declined;
        }

        if (parked.TryTakeReversal(message.NetworkRef))
        {
            parked.TryTake(message.NetworkRef, out _);
            var reversed = await ApplyAsync(holder.TenantId, new NetworkReversal(message.NetworkRef), ct);
            if (reversed == NetworkOutcome.Applied)
            {
                await ops.ConvergeAsync(holder.TenantId, NetworkOpsKinds.OrphanReversal, message.NetworkRef, ct);
            }

            return NetworkOutcome.Applied;
        }

        if (parked.TryTake(message.NetworkRef, out var early) && early is not null)
        {
            await ApplyClearingForAsync(holder.TenantId, early, ct);
            await ops.ConvergeAsync(holder.TenantId, ParkKinds, new HashSet<string>(StringComparer.Ordinal), ct);
        }

        return NetworkOutcome.Applied;
    }

    public async Task<NetworkOutcome> ApplyAsync(string tenantId, NetworkReversal message, CancellationToken ct)
    {
        var paymentId = PaymentIdFor(tenantId, message.NetworkRef);
        var payment = await payments.LoadAsync(paymentId, ct);
        if (payment is null)
        {
            parked.Park(message);
            await ops.DetectAsync(tenantId, NetworkOpsKinds.OrphanReversal, message.NetworkRef, "A reversal arrived with no authorization. It is parked and applied if the authorization shows up.", ct);
            return NetworkOutcome.Parked;
        }

        if (payment.Status != CardPaymentStatus.Authorized)
        {
            return NetworkOutcome.Ignored;
        }

        var result = await reverse.HandleAsync(new ReverseCardCommand(paymentId, $"net:rev:{message.NetworkRef}"), ct);
        return result.IsSuccess ? NetworkOutcome.Applied : await UnappliedAsync(tenantId, message.NetworkRef, "reversal", result.Error, ct);
    }

    public Task<NetworkOutcome> ApplyAsync(string tenantId, NetworkClearing message, CancellationToken ct) =>
        ApplyClearingForAsync(tenantId, message, ct);

    public async Task<IReadOnlyList<NetworkOutcome>> ApplyAsync(string tenantId, NetworkSettlementBatch batch, CancellationToken ct)
    {
        var outcomes = new List<NetworkOutcome>();
        var linesTotal = batch.Lines.Aggregate(Int128.Zero, (sum, l) => sum + l.AmountMinor);
        if (linesTotal != batch.TotalMinor)
        {
            await ops.DetectAsync(tenantId, NetworkOpsKinds.SettlementBatchTotal, batch.BatchId, $"Lines sum to {linesTotal} but the batch declares {batch.TotalMinor}.", ct);
        }

        foreach (var line in batch.Lines)
        {
            outcomes.Add(await SettleLineAsync(tenantId, line, ct));
        }

        return outcomes;
    }

    private async Task<NetworkOutcome> ApplyClearingForAsync(string tenantId, NetworkClearing clearing, CancellationToken ct)
    {
        var paymentId = PaymentIdFor(tenantId, clearing.NetworkRef);
        var payment = await payments.LoadAsync(paymentId, ct);
        if (payment is null)
        {
            parked.Park(clearing);
            await ops.DetectAsync(tenantId, NetworkOpsKinds.OrphanClearing, clearing.NetworkRef, $"Clearing {clearing.ClearingId} for {clearing.AmountMinor} arrived with no authorization.", ct);
            return NetworkOutcome.Parked;
        }

        if (!string.Equals(payment.Currency, clearing.Currency, StringComparison.Ordinal))
        {
            await ops.DetectAsync(tenantId, NetworkOpsKinds.ConflictingClearing, clearing.NetworkRef, $"Clearing in {clearing.Currency} for a {payment.Currency} authorization.", ct);
            return NetworkOutcome.Flagged;
        }

        switch (payment.Status)
        {
            case CardPaymentStatus.Captured or CardPaymentStatus.Settled:
                if (payment.Captured == clearing.AmountMinor)
                {
                    return NetworkOutcome.Duplicate;
                }

                await ops.DetectAsync(tenantId, NetworkOpsKinds.ConflictingClearing, clearing.NetworkRef, $"Captured {payment.Captured} but a clearing says {clearing.AmountMinor}.", ct);
                return NetworkOutcome.Flagged;
            case CardPaymentStatus.Reversed or CardPaymentStatus.Refunded:
                await ops.DetectAsync(tenantId, NetworkOpsKinds.ClearingAfterReversal, clearing.NetworkRef, $"Clearing for {clearing.AmountMinor} after the payment was {payment.Status}.", ct);
                return NetworkOutcome.Flagged;
        }

        if (clearing.AmountMinor <= 0 || clearing.AmountMinor > payment.MaxCapture(CardPolicy.NetworkOverCaptureBasisPoints))
        {
            await ops.DetectAsync(tenantId, NetworkOpsKinds.ClearingOverTolerance, clearing.NetworkRef, $"Clearing {clearing.AmountMinor} against an authorization of {payment.Authorized}.", ct);
            return NetworkOutcome.Flagged;
        }

        var result = await capture.HandleAsync(new CaptureCardCommand(paymentId, clearing.AmountMinor, $"net:clr:{clearing.ClearingId}", CardPolicy.NetworkOverCaptureBasisPoints), ct);
        return result.IsSuccess ? NetworkOutcome.Applied : await UnappliedAsync(tenantId, clearing.NetworkRef, "clearing", result.Error, ct);
    }

    private async Task<NetworkOutcome> SettleLineAsync(string tenantId, SettlementLine line, CancellationToken ct)
    {
        var paymentId = PaymentIdFor(tenantId, line.NetworkRef);
        var payment = await payments.LoadAsync(paymentId, ct);
        if (payment is null || payment.Status is CardPaymentStatus.Authorized or CardPaymentStatus.Reversed or CardPaymentStatus.Refunded
            || payment.Captured != line.AmountMinor)
        {
            await ops.DetectAsync(tenantId, NetworkOpsKinds.SettlementMismatch, line.NetworkRef, $"Settlement says {line.AmountMinor}; the ledger has {payment?.Status.ToString() ?? "nothing"} with {payment?.Captured ?? 0}.", ct);
            return NetworkOutcome.Flagged;
        }

        if (payment.Status == CardPaymentStatus.Settled)
        {
            return NetworkOutcome.Duplicate;
        }

        var result = await settle.HandleAsync(new SettleCardCommand(paymentId, $"net:set:{line.NetworkRef}"), ct);
        return result.IsSuccess ? NetworkOutcome.Applied : await UnappliedAsync(tenantId, line.NetworkRef, "settlement", result.Error, ct);
    }

    /// <summary>A network message we accepted and could not apply is never just a return value: it opens an item a person will see.</summary>
    private async Task<NetworkOutcome> UnappliedAsync(string tenantId, string networkRef, string message, Error error, CancellationToken ct)
    {
        LabMetrics.ExternalOutcomeUnknown("card_network", "unapplied");
        await ops.DetectAsync(tenantId, NetworkOpsKinds.Unapplied, $"{networkRef}:{message}", $"The {message} could not be applied to the ledger ({error.Code}). No money moved for it.", ct);
        return NetworkOutcome.Flagged;
    }
}
