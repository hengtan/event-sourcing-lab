using Microsoft.Extensions.Logging;

namespace Lab.Messaging;

/// <summary>
/// Creating topics and queues is a startup chore that must not depend on the broker being up first. A fresh stack starts the services
/// and the broker together, and a broker that needs a minute to format its storage used to leave the service stuck or dead.
/// The attempt is repeated with a growing, capped pause until it works or the host stops. It never gives up and never throws while the host runs.
/// </summary>
public static class BrokerEnsure
{
    public static readonly TimeSpan DefaultInitialDelay = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan DefaultMaxDelay = TimeSpan.FromSeconds(5);

    public static async Task UntilAsync(
        Func<CancellationToken, Task> attempt, string what, ILogger? logger, CancellationToken ct, TimeSpan? initialDelay = null, TimeSpan? maxDelay = null)
    {
        var delay = initialDelay ?? DefaultInitialDelay;
        var ceiling = maxDelay ?? DefaultMaxDelay;
        for (var tries = 1; ; tries++)
        {
            try
            {
                await attempt(ct);
                if (tries > 1)
                {
                    logger?.LogInformation("{What} succeeded on attempt {Attempt}.", what, tries);
                }

                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "{What} failed on attempt {Attempt}; trying again in {Delay}.", what, tries, delay);
            }

            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            delay = TimeSpan.FromTicks(Math.Min(ceiling.Ticks, delay.Ticks * 2));
        }
    }
}
