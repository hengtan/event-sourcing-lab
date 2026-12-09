namespace Lab.Sagas;

public sealed record SagaRetryPolicy(int MaxAttempts, Func<int, TimeSpan> Backoff)
{
    public static SagaRetryPolicy Immediate(int maxAttempts) => new(maxAttempts, _ => TimeSpan.Zero);

    public static SagaRetryPolicy Exponential(int maxAttempts, TimeSpan baseDelay) =>
        new(maxAttempts, attempt => baseDelay * Math.Pow(2, attempt - 1));
}
