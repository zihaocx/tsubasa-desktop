namespace TsubasaDesk.Core.Networking;

/// <summary>Bounds and timing for automatic recovery of an unexpectedly broken session.</summary>
public static class AutoReconnectPolicy
{
    public const int MaxAttempts = 3;
    public const int HealthFailureThreshold = 3;
    public static readonly TimeSpan HealthCheckInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan HealthyResetDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10)
    ];

    public static bool CanRetry(int failedAttempts) => failedAttempts >= 0 && failedAttempts < MaxAttempts;

    public static TimeSpan DelayBeforeNextAttempt(int failedAttempts)
    {
        if (failedAttempts < 0) throw new ArgumentOutOfRangeException(nameof(failedAttempts));
        return RetryDelays[Math.Min(failedAttempts, RetryDelays.Length - 1)];
    }
}

/// <summary>
/// Counts consecutive failed probes and signals once the reconnect threshold is reached.
/// A successful probe clears the streak; so does returning true from <see cref="RecordFailure"/>.
/// </summary>
public sealed class HealthFailureTracker
{
    private readonly int _threshold;

    public HealthFailureTracker(int threshold = AutoReconnectPolicy.HealthFailureThreshold)
    {
        if (threshold < 1) throw new ArgumentOutOfRangeException(nameof(threshold));
        _threshold = threshold;
    }

    public int ConsecutiveFailures { get; private set; }

    public void Reset() => ConsecutiveFailures = 0;

    public void RecordSuccess() => ConsecutiveFailures = 0;

    public bool RecordFailure()
    {
        if (ConsecutiveFailures < int.MaxValue) ConsecutiveFailures++;
        if (ConsecutiveFailures < _threshold) return false;
        ConsecutiveFailures = 0;
        return true;
    }
}
