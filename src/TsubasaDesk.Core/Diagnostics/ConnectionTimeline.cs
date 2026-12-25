namespace TsubasaDesk.Core.Diagnostics;

public sealed record ConnectionSample(
    DateTimeOffset Time,
    double RttMs,
    double LossPercent,
    long BytesUp,
    long BytesDown);

public sealed record ConnectionEvent(DateTimeOffset Time, string Kind, string Message);

/// <summary>Bounded in-memory session history for the diagnostic charts window.</summary>
public sealed class ConnectionTimeline
{
    private readonly object _gate = new();
    private readonly Queue<ConnectionSample> _samples = new();
    private readonly Queue<ConnectionEvent> _events = new();
    private ConnectionSample? _lastSample;

    public int MaxSamples { get; init; } = 450;
    public int MaxEvents { get; init; } = 120;
    public ConnectionSample? LastSample { get { lock (_gate) return _lastSample; } }

    public void AddSample(ConnectionSample sample)
    {
        lock (_gate)
        {
            _lastSample = sample;
            _samples.Enqueue(sample);
            while (_samples.Count > Math.Max(1, MaxSamples)) _samples.Dequeue();
        }
    }

    public void AddEvent(DateTimeOffset time, string kind, string message)
    {
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(message)) return;
        lock (_gate)
        {
            // Collapse identical consecutive notices generated within the same UI tick.
            if (_events.Count > 0 && _events.Last() is { } last && last.Kind == kind && last.Message == message &&
                Math.Abs((time - last.Time).TotalSeconds) < 0.5) return;
            _events.Enqueue(new ConnectionEvent(time, kind, message));
            while (_events.Count > Math.Max(1, MaxEvents)) _events.Dequeue();
        }
    }

    public IReadOnlyList<ConnectionSample> GetSamples()
    {
        lock (_gate) return _samples.ToArray();
    }

    public IReadOnlyList<ConnectionEvent> GetEvents()
    {
        lock (_gate) return _events.ToArray();
    }
}
