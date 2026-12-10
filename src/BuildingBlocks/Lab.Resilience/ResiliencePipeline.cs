namespace Lab.Resilience;

/// <summary>Retry outside, breaker inside: every attempt counts toward the breaker, and an open breaker ends the retries at once.</summary>
public sealed class ResiliencePipeline(RetryPolicy retry, CircuitBreaker breaker, Func<Exception, bool> isTransient)
{
    public CircuitBreaker Breaker => breaker;

    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct) =>
        retry.ExecuteAsync(token => breaker.ExecuteAsync(operation, isTransient, token), isTransient, ct);
}
