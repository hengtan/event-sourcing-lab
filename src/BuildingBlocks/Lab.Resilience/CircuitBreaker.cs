namespace Lab.Resilience;

public enum CircuitState
{
    Closed,
    Open,
    HalfOpen,
}

public sealed class BrokenCircuitException(string name, TimeSpan retryAfter)
    : Exception($"The circuit '{name}' is open. Calls are refused for another {retryAfter.TotalSeconds:0.#}s so a struggling dependency can recover.")
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}

/// <summary>
/// Stops calling a dependency that keeps failing. After <paramref name="failureThreshold"/> failures in a row it opens and refuses calls at once;
/// after <paramref name="breakDuration"/> it lets one probe through, and the probe's result closes it again or reopens it.
/// </summary>
public sealed class CircuitBreaker(string name, int failureThreshold, TimeSpan breakDuration, TimeProvider time)
{
    private readonly Lock _gate = new();
    private int _failures;
    private DateTimeOffset _openedAt;
    private CircuitState _state = CircuitState.Closed;
    private bool _probing;

    public string Name { get; } = name;

    public CircuitState State
    {
        get
        {
            lock (_gate)
            {
                return StateNow();
            }
        }
    }

    public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, Func<Exception, bool> countsAsFailure, CancellationToken ct)
    {
        Admit();
        try
        {
            var result = await operation(ct);
            Succeeded();
            return result;
        }
        catch (Exception ex) when (countsAsFailure(ex))
        {
            Failed();
            throw;
        }
        catch
        {
            Succeeded();
            throw;
        }
    }

    private CircuitState StateNow()
    {
        if (_state == CircuitState.Open && time.GetUtcNow() - _openedAt >= breakDuration)
        {
            _state = CircuitState.HalfOpen;
            _probing = false;
        }

        return _state;
    }

    private void Admit()
    {
        lock (_gate)
        {
            switch (StateNow())
            {
                case CircuitState.Open:
                    throw new BrokenCircuitException(Name, breakDuration - (time.GetUtcNow() - _openedAt));
                case CircuitState.HalfOpen when _probing:
                    throw new BrokenCircuitException(Name, TimeSpan.Zero);
                case CircuitState.HalfOpen:
                    _probing = true;
                    break;
            }
        }
    }

    private void Succeeded()
    {
        lock (_gate)
        {
            _failures = 0;
            _probing = false;
            _state = CircuitState.Closed;
        }
    }

    private void Failed()
    {
        lock (_gate)
        {
            _probing = false;
            _failures++;
            if (_state == CircuitState.HalfOpen || _failures >= failureThreshold)
            {
                _state = CircuitState.Open;
                _openedAt = time.GetUtcNow();
            }
        }
    }
}
