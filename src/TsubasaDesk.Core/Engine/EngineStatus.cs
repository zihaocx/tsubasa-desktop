using System.Text.Json.Serialization;

namespace TsubasaDesk.Core.Engine;

public sealed class EngineStatus
{
    [JsonPropertyName("active")] public string? Active { get; set; }
    [JsonPropertyName("exits")] public List<string>? Exits { get; set; }
    [JsonPropertyName("stats")] public EngineStats? Stats { get; set; }
    [JsonPropertyName("version")] public string? Version { get; set; }
    [JsonPropertyName("waiting")] public EngineWaiting? Waiting { get; set; }
}

public sealed class EngineStats
{
    [JsonPropertyName("rtt_ms")] public double RttMs { get; set; }
    [JsonPropertyName("min_rtt_ms")] public double MinRttMs { get; set; }
    [JsonPropertyName("loss_pct")] public double LossPercent { get; set; }
    [JsonPropertyName("bytes_up")] public long BytesUp { get; set; }
    [JsonPropertyName("bytes_down")] public long BytesDown { get; set; }
    [JsonPropertyName("secured")] public bool Secured { get; set; }
}

public sealed class EngineWaiting
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("problem")] public string? Problem { get; set; }
}
