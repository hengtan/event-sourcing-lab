using Microsoft.Extensions.Configuration;

namespace Lab.Gateway;

public sealed record GatewaySettings(int MaxAttempts, long MaxReplayableBodyBytes, TimeSpan FrameBoundaryWait)
{
    public static GatewaySettings From(IConfiguration configuration) =>
        new(
            Math.Clamp(configuration.GetValue("Gateway:Retry:MaxAttempts", 3), 1, 10),
            Math.Max(0, configuration.GetValue("Gateway:Retry:MaxReplayableBodyBytes", 64L * 1024)),
            TimeSpan.FromMilliseconds(Math.Max(0, configuration.GetValue("Gateway:Drain:FrameBoundaryWaitMs", 1000))));
}
