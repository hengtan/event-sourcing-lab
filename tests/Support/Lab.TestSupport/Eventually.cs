namespace Lab.TestSupport;

public static class Eventually
{
    /// <summary>Polls until the check passes, for eventually consistent read models.</summary>
    public static async Task<T> AsyncValue<T>(Func<Task<T?>> read, TimeSpan? timeout = null) where T : class
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        while (true)
        {
            var value = await read();
            if (value is not null)
            {
                return value;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The read model did not converge in time.");
            }

            await Task.Delay(100);
        }
    }

    public static async Task Satisfies<T>(Func<Task<T>> read, Func<T, bool> predicate, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        while (true)
        {
            var value = await read();
            if (predicate(value))
            {
                return;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Condition not met in time. Last value: {value}");
            }

            await Task.Delay(100);
        }
    }
}
