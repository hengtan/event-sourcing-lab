namespace Lab.Kafka;

public static class KafkaMetadataConvergence
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan DefaultPause = TimeSpan.FromMilliseconds(100);

    public static async Task<T> UntilAsync<T>(Func<T> read, Func<T, bool> settled, string what, TimeSpan? timeout = null, TimeSpan? pause = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? DefaultTimeout);
        while (true)
        {
            var value = read();
            if (settled(value))
            {
                return value;
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"Broker metadata did not converge in time: {what}. Last value: {value}");
            }

            await Task.Delay(pause ?? DefaultPause);
        }
    }
}
