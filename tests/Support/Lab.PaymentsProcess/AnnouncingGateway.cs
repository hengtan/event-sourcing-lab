using Lab.Payments;

namespace Lab.PaymentsProcess;

/// <summary>
/// The gateway of the Payments instance the chaos test freezes. It writes a line before every charge and holds the first one for a while,
/// so the test knows the instance is inside the inbox transaction, with the inbox row written and not committed, when it sends SIGSTOP.
/// Later charges are not held, so the instance drains at full speed once it is resumed.
/// </summary>
public sealed class AnnouncingGateway(IPaymentGateway inner, TimeSpan holdFirst, TextWriter signal) : IPaymentGateway
{
    public const string HoldVariable = "LAB_CHAOS_HOLD_FIRST_CHARGE_MS";

    public const string Charging = "chaos: charging ";

    private int _charges;

    public async Task<GatewayResult> ChargeAsync(Guid orderId, Guid customerId, decimal amount, CancellationToken ct)
    {
        await signal.WriteLineAsync(Charging + orderId);
        await signal.FlushAsync(CancellationToken.None);
        if (Interlocked.Increment(ref _charges) == 1 && holdFirst > TimeSpan.Zero)
        {
            await Task.Delay(holdFirst, CancellationToken.None);
        }

        return await inner.ChargeAsync(orderId, customerId, amount, ct);
    }
}
