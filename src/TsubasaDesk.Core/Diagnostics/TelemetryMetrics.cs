namespace TsubasaDesk.Core.Diagnostics;

/// <summary>
/// Small, UI-independent calculations for the live telemetry view. They use
/// the existing two-second connection samples rather than asking Yamabiko for
/// extra fields that the official 312.25 control API does not expose.
/// </summary>
public static class TelemetryMetrics
{
    public const int MaxRatePoints = 48;
    public const int MaxJitterPoints = 12;

    /// <summary>Downstream bytes/second for each valid consecutive sample pair in the current session.</summary>
    public static IReadOnlyList<double> DownRateHistory(
        IReadOnlyList<ConnectionSample> samples,
        DateTimeOffset? since = null,
        int maxPoints = MaxRatePoints)
    {
        if (samples.Count < 2 || maxPoints <= 0) return [];
        var rates = new List<double>();
        for (var i = 1; i < samples.Count; i++)
        {
            var previous = samples[i - 1];
            var current = samples[i];
            if (since is { } cutoff && (previous.Time < cutoff || current.Time < cutoff)) continue;
            var seconds = (current.Time - previous.Time).TotalSeconds;
            if (seconds <= 0.5 || seconds > 15) continue;
            rates.Add(Math.Max(0, current.BytesDown - previous.BytesDown) / seconds);
        }
        if (rates.Count > maxPoints) rates.RemoveRange(0, rates.Count - maxPoints);
        return rates;
    }

    /// <summary>Most recent upstream/downstream rate, or null until a valid pair exists.</summary>
    public static (double? Down, double? Up) LatestRates(
        IReadOnlyList<ConnectionSample> samples,
        DateTimeOffset? since = null)
    {
        if (samples.Count < 2) return (null, null);
        var previous = samples[^2];
        var current = samples[^1];
        if (since is { } cutoff && (previous.Time < cutoff || current.Time < cutoff)) return (null, null);
        var seconds = (current.Time - previous.Time).TotalSeconds;
        if (seconds <= 0.5 || seconds > 15) return (null, null);
        return (
            Math.Max(0, current.BytesDown - previous.BytesDown) / seconds,
            Math.Max(0, current.BytesUp - previous.BytesUp) / seconds);
    }

    /// <summary>
    /// Mean absolute RTT change between consecutive local samples. Yamabiko
    /// 312.25's /status does not expose the link's RTTVar, so the UI labels
    /// this explicitly as a sampled variation instead of calling it jitter.
    /// </summary>
    public static double? RttVariationMs(
        IReadOnlyList<ConnectionSample> samples,
        DateTimeOffset? since = null,
        int maxPoints = MaxJitterPoints)
    {
        if (samples.Count < 2 || maxPoints < 2) return null;
        var values = new List<double>();
        for (var i = samples.Count - 1; i >= 0 && values.Count < maxPoints; i--)
        {
            var sample = samples[i];
            if (since is { } cutoff && sample.Time < cutoff) break;
            if (double.IsFinite(sample.RttMs) && sample.RttMs > 0) values.Add(sample.RttMs);
        }
        if (values.Count < 2) return null;
        values.Reverse();
        var total = 0d;
        for (var i = 1; i < values.Count; i++) total += Math.Abs(values[i] - values[i - 1]);
        return total / (values.Count - 1);
    }
}
