using System.Text.Json.Serialization;

namespace TsubasaDesk.Core.Engine;

public sealed class EngineStatus
{
    [JsonPropertyName("active")] public string? Active { get; set; }
    [JsonPropertyName("exits")] public List<string>? Exits { get; set; }
    [JsonPropertyName("stats")] public EngineStats? Stats { get; set; }
    [JsonPropertyName("version")] public string? Version { get; set; }
    [JsonPropertyName("waiting")] public EngineWaiting? Waiting { get; set; }
    [JsonPropertyName("score")] public int? Score { get; set; }
    [JsonPropertyName("paths")] public List<EnginePathStatus>? Paths { get; set; }
}

public sealed class EngineStats
{
    [JsonPropertyName("rtt_ms")] public double RttMs { get; set; }
    [JsonPropertyName("min_rtt_ms")] public double MinRttMs { get; set; }
    [JsonPropertyName("btlbw_mbps")] public double BtlBwMbps { get; set; }
    [JsonPropertyName("loss_pct")] public double LossPercent { get; set; }
    [JsonPropertyName("window_lo")] public int WindowLo { get; set; }
    [JsonPropertyName("window_hi")] public int WindowHi { get; set; }
    [JsonPropertyName("max_wire")] public int MaxWire { get; set; }
    [JsonPropertyName("delivered")] public long Delivered { get; set; }
    [JsonPropertyName("recovered")] public long Recovered { get; set; }
    [JsonPropertyName("bytes_up")] public long BytesUp { get; set; }
    [JsonPropertyName("bytes_down")] public long BytesDown { get; set; }
    [JsonPropertyName("secured")] public bool Secured { get; set; }
}

public sealed class EnginePathStatus
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("active")] public bool Active { get; set; }
    [JsonPropertyName("active_in")] public bool ActiveIn { get; set; }
    [JsonPropertyName("dead")] public bool Dead { get; set; }
    [JsonPropertyName("rtt_ms")] public double RttMs { get; set; }
    [JsonPropertyName("loss")] public double? Loss { get; set; }
    [JsonPropertyName("loss_in")] public double? LossIn { get; set; }
    [JsonPropertyName("sent")] public long Sent { get; set; }
    [JsonPropertyName("received")] public long Received { get; set; }
}

public sealed record EnginePathSnapshot(
    int Id,
    bool Active,
    bool ActiveIn,
    bool Dead,
    double RttMs,
    double? Loss,
    double? LossIn,
    long Sent,
    long Received);

/// <summary>
/// A stable, presentation-friendly view of one Yamabiko /status snapshot.
/// Loss values are percentages (0–100); path loss values are fractions (0–1).
/// </summary>
public sealed record EngineTelemetry(
    double RttMs,
    double MinRttMs,
    double LossPercent,
    double BtlBwMbps,
    int MaxWire,
    int WindowLo,
    int WindowHi,
    long Delivered,
    long Recovered,
    long BytesUp,
    long BytesDown,
    bool Secured,
    int? Score,
    IReadOnlyList<EnginePathSnapshot> Paths)
{
    public static EngineTelemetry? FromStatus(EngineStatus? status)
    {
        var stats = status?.Stats;
        if (stats is null) return null;
        var paths = status!.Paths?.Select(p => new EnginePathSnapshot(
            p.Id, p.Active, p.ActiveIn, p.Dead, p.RttMs, p.Loss, p.LossIn, p.Sent, p.Received)).ToArray() ?? [];
        return new EngineTelemetry(
            stats.RttMs, stats.MinRttMs, stats.LossPercent, stats.BtlBwMbps,
            stats.MaxWire, stats.WindowLo, stats.WindowHi, stats.Delivered, stats.Recovered,
            stats.BytesUp, stats.BytesDown, stats.Secured, status.Score, paths);
    }
}

public sealed class EngineWaiting
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("problem")] public string? Problem { get; set; }
}
