using Microsoft.Extensions.Options;

namespace Lab.Gateway.Strangler;

/// <summary>
/// Holds the plan in force. A configuration reload swaps it atomically, which is how the stage moves and how the rollback switch
/// takes effect without a restart. A reload that fails validation, or that would move a retired seam back, is logged, counted and
/// ignored, so a typo never takes a seam down.
/// An invalid plan at startup stops the gateway from starting.
/// </summary>
public sealed class StranglerPlans : IDisposable
{
    private readonly ILogger<StranglerPlans> _logger;
    private readonly IDisposable? _subscription;
    private StranglerPlan _current;

    public StranglerPlans(IOptionsMonitor<StranglerOptions> monitor, ILogger<StranglerPlans> logger)
    {
        _logger = logger;
        _current = StranglerPlan.Compile(monitor.CurrentValue, out var errors);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid Strangler configuration: " + string.Join(" ", errors));
        }

        _subscription = monitor.OnChange(Reload);
    }

    public StranglerPlan Current => Volatile.Read(ref _current);

    public void Dispose() => _subscription?.Dispose();

    private void Reload(StranglerOptions options)
    {
        var next = StranglerPlan.Compile(options, out var compileErrors);
        var errors = compileErrors.Count > 0 ? compileErrors : StranglerPlan.TransitionErrors(Current, next);
        if (errors.Count > 0)
        {
            StranglerMetrics.Rejected();
            _logger.LogError("Strangler configuration reload refused, the previous plan stays in force: {Errors}", string.Join(" ", errors));
            return;
        }

        Volatile.Write(ref _current, next);
        _logger.LogInformation("Strangler plan reloaded: {Seams}", string.Join(", ", next.Seams.Select(s => $"{s.Name}={(s.Rollback ? "rollback" : s.Stage.ToString())}")));
    }
}
