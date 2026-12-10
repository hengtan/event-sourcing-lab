using Lab.Accounts.Application;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Accounts.Tests;

public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public static class HotCaches
{
    public static FailOpenHotReadCache Default() => Over(new InMemoryHotReadCache(HotReadCacheOptions.Default, TimeProvider.System), TimeProvider.System);

    public static FailOpenHotReadCache Over(IHotReadCache inner, TimeProvider clock, HotReadCacheOptions? options = null) =>
        new(inner, options ?? HotReadCacheOptions.Default, clock, NullLogger<FailOpenHotReadCache>.Instance);
}
