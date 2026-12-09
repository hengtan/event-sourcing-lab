using System.Diagnostics.Metrics;

namespace Lab.TestSupport;

/// <summary>Collects what the lab meter reports. Filter by a tag value that only your test creates, because every test in the process shares the meter.</summary>
public sealed class MetricRecorder : IDisposable
{
    public sealed record Sample(string Name, double Value, IReadOnlyDictionary<string, object?> Tags);

    private readonly MeterListener _listener = new();
    private readonly List<Sample> _samples = [];

    public MetricRecorder(string meterName = "Lab")
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == meterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>(Record);
        _listener.SetMeasurementEventCallback<double>(Record);
        _listener.Start();
    }

    private void Record<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state) where T : struct
    {
        var sample = new Sample(instrument.Name, Convert.ToDouble(value), tags.ToArray().ToDictionary(t => t.Key, t => t.Value));
        lock (_samples)
        {
            _samples.Add(sample);
        }
    }

    public IReadOnlyList<Sample> Of(string name, string? tag = null, string? value = null)
    {
        lock (_samples)
        {
            return _samples.Where(s => s.Name == name && (tag is null || s.Tags.TryGetValue(tag, out var v) && Equals(v, value))).ToList();
        }
    }

    public double Sum(string name, string? tag = null, string? value = null) => Of(name, tag, value).Sum(s => s.Value);

    /// <summary>Reads gauges, which only report when asked.</summary>
    public double Gauge(string name)
    {
        _listener.RecordObservableInstruments();
        lock (_samples)
        {
            return _samples.Last(s => s.Name == name).Value;
        }
    }

    public void Dispose() => _listener.Dispose();
}
