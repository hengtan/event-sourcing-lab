namespace Lab.Resilience;

public sealed record RetryOptions(int MaxAttempts = 4, TimeSpan? BaseDelay = null, TimeSpan? MaxDelay = null, double Jitter = 0.2)
{
    public TimeSpan Base => BaseDelay ?? TimeSpan.FromMilliseconds(200);

    public TimeSpan Cap => MaxDelay ?? TimeSpan.FromSeconds(5);
}

/// <summary>Retries a transient failure with exponential backoff and jitter. The delay and the dice are injected, so tests run without waiting.</summary>
public sealed class RetryPolicy(RetryOptions options, Func<TimeSpan, CancellationToken, Task>? delay = null, Random? random = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly Random _random = random ?? Random.Shared;

    public TimeSpan DelayFor(int failedAttempt)
    {
        var exponential = Math.Min(options.Cap.TotalMilliseconds, options.Base.TotalMilliseconds * Math.Pow(2, failedAttempt - 1));
        var spread = 1 + ((_random.NextDouble() * 2) - 1) * options.Jitter;
        return TimeSpan.FromMilliseconds(exponential * spread);
    }

    public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, Func<Exception, bool> isTransient, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation(ct);
            }
            catch (Exception ex) when (attempt < options.MaxAttempts && isTransient(ex) && ex is not BrokenCircuitException)
            {
                await _delay(DelayFor(attempt), ct);
            }
        }
    }
}
