using System.Text.Json;
using TsubasaDesk.Core.Diagnostics;
using TsubasaDesk.Core.Engine;

namespace TsubasaDesk.Tests;

public sealed class TelemetryTests
{
    [Fact]
    public void Engine_status_reads_score_paths_and_extended_stats()
    {
        const string json = """
            {
              "active": "exit-1",
              "version": "313.05",
              "score": 87,
              "stats": {
                "rtt_ms": 259.2,
                "min_rtt_ms": 197.1,
                "btlbw_mbps": 11.46,
                "loss_pct": 0.05,
                "window_lo": 7,
                "window_hi": 16,
                "max_wire": 1449,
                "delivered": 2,
                "recovered": 1,
                "bytes_up": 301500,
                "bytes_down": 15900000,
                "secured": true
              },
              "paths": [
                {"id":0,"active":true,"active_in":true,"dead":false,"rtt_ms":216,"loss":0.0,"loss_in":0.01,"sent":120,"received":118},
                {"id":1,"active":false,"active_in":false,"dead":true,"rtt_ms":0,"sent":0,"received":0}
              ]
            }
            """;

        var status = JsonSerializer.Deserialize<EngineStatus>(json)!;
        var telemetry = EngineTelemetry.FromStatus(status)!;

        Assert.Equal(87, status.Score);
        Assert.NotNull(status.Paths);
        Assert.Equal(2, status.Paths!.Count);
        Assert.Equal(0.01, status.Paths[0].LossIn);
        Assert.Null(status.Paths[1].Loss);
        Assert.Equal(259.2, telemetry.RttMs);
        Assert.Equal(197.1, telemetry.MinRttMs);
        Assert.Equal(11.46, telemetry.BtlBwMbps);
        Assert.Equal(1449, telemetry.MaxWire);
        Assert.Equal(7, telemetry.WindowLo);
        Assert.Equal(16, telemetry.WindowHi);
        Assert.Equal(2, telemetry.Delivered);
        Assert.Equal(1, telemetry.Recovered);
        Assert.Equal(87, telemetry.Score);
        Assert.Equal(2, telemetry.Paths.Count);
        Assert.True(telemetry.Paths[0].ActiveIn);
        Assert.Equal(0.0, telemetry.Paths[0].Loss);
        Assert.Equal(216, telemetry.Paths[0].RttMs);
        Assert.True(telemetry.Paths[1].Dead);
        Assert.Null(telemetry.Paths[1].Loss);
    }

    [Fact]
    public void Older_status_without_optional_telemetry_still_parses()
    {
        var status = JsonSerializer.Deserialize<EngineStatus>(
            """{"version":"312.25","stats":{"rtt_ms":42,"min_rtt_ms":40,"loss_pct":0.5,"bytes_up":10,"bytes_down":20,"secured":true}}""")!;
        var telemetry = EngineTelemetry.FromStatus(status)!;

        Assert.Null(status.Score);
        Assert.Null(status.Paths);
        Assert.Empty(telemetry.Paths);
        Assert.Equal(0, telemetry.BtlBwMbps);
        Assert.Equal(0, telemetry.MaxWire);
        Assert.Equal(0, telemetry.Delivered);
        Assert.Null(telemetry.Score);
        Assert.Null(EngineTelemetry.FromStatus(new EngineStatus()));
        Assert.Null(EngineTelemetry.FromStatus(null));
    }

    [Fact]
    public void Rate_history_uses_current_session_pairs_and_keeps_the_latest_points()
    {
        var t0 = new DateTimeOffset(2026, 12, 26, 22, 0, 0, TimeSpan.FromHours(8));
        var samples = new[]
        {
            new ConnectionSample(t0, 100, 0, 0, 1000),
            new ConnectionSample(t0.AddSeconds(2), 120, 0, 500, 3048),
            new ConnectionSample(t0.AddSeconds(4), 110, 0, 1500, 7144),
            new ConnectionSample(t0.AddSeconds(10), 130, 0, 1600, 9200)
        };

        var rates = TelemetryMetrics.DownRateHistory(samples);

        Assert.Equal(3, rates.Count);
        Assert.Equal(1024, rates[0], 6);
        Assert.Equal(2048, rates[1], 6);
        Assert.Equal(2056d / 6d, rates[2], 6);
        var current = TelemetryMetrics.DownRateHistory(samples, t0.AddSeconds(2));
        Assert.Equal([2048d, 2056d / 6d], current);
        var latestTwo = TelemetryMetrics.DownRateHistory(samples, maxPoints: 2);
        Assert.Equal([2048d, 2056d / 6d], latestTwo);
    }

    [Fact]
    public void Latest_rates_skip_long_gaps_and_negative_deltas_are_clamped()
    {
        var t0 = new DateTimeOffset(2026, 12, 26, 22, 0, 0, TimeSpan.FromHours(8));
        var valid = new[]
        {
            new ConnectionSample(t0, 100, 0, 1000, 5000),
            new ConnectionSample(t0.AddSeconds(2), 100, 0, 1500, 4096)
        };
        var (down, up) = TelemetryMetrics.LatestRates(valid);
        Assert.Equal(0, down!.Value, 6);
        Assert.Equal(250, up!.Value, 6);

        var gapped = new[]
        {
            valid[0],
            valid[1],
            new ConnectionSample(t0.AddSeconds(30), 100, 0, 3000, 9000)
        };
        Assert.Equal((null, null), TelemetryMetrics.LatestRates(gapped));
        Assert.Equal([0d], TelemetryMetrics.DownRateHistory(gapped));
        Assert.Equal((null, null), TelemetryMetrics.LatestRates([valid[0]]));
    }

    [Fact]
    public void Up_rate_history_uses_the_same_session_pairs_and_limits()
    {
        var t0 = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.FromHours(8));
        var samples = new[]
        {
            new ConnectionSample(t0, 100, 0, 0, 1000),
            new ConnectionSample(t0.AddSeconds(2), 120, 0, 500, 3048),
            new ConnectionSample(t0.AddSeconds(4), 110, 0, 1500, 7144),
            new ConnectionSample(t0.AddSeconds(10), 130, 0, 1600, 9200),
            new ConnectionSample(t0.AddSeconds(30), 130, 0, 3000, 9200)
        };

        Assert.Equal([250d, 500d, 100d / 6d], TelemetryMetrics.UpRateHistory(samples));
        Assert.Equal([500d, 100d / 6d], TelemetryMetrics.UpRateHistory(samples, t0.AddSeconds(2)));
        Assert.Equal([500d, 100d / 6d], TelemetryMetrics.UpRateHistory(samples, maxPoints: 2));
        Assert.Equal([0d], TelemetryMetrics.UpRateHistory([
            new ConnectionSample(t0, 100, 0, 3000, 0),
            new ConnectionSample(t0.AddSeconds(2), 100, 0, 2000, 0)
        ]));
        Assert.Empty(TelemetryMetrics.UpRateHistory([
            new ConnectionSample(t0, 100, 0, 3000, 0),
            new ConnectionSample(t0.AddSeconds(20), 100, 0, 4000, 0)
        ]));
        Assert.Empty(TelemetryMetrics.UpRateHistory([samples[0]]));
    }

    [Fact]
    public void Sampled_rtt_variation_respects_current_session_and_ignores_unknown_rtt()
    {
        var t0 = new DateTimeOffset(2026, 12, 26, 22, 0, 0, TimeSpan.FromHours(8));
        var samples = new[]
        {
            new ConnectionSample(t0, 100, 0, 0, 0),
            new ConnectionSample(t0.AddSeconds(2), 120, 0, 0, 0),
            new ConnectionSample(t0.AddSeconds(4), 140, 0, 0, 0),
            new ConnectionSample(t0.AddSeconds(6), 0, 0, 0, 0),
            new ConnectionSample(t0.AddSeconds(8), 150, 0, 0, 0)
        };

        Assert.Equal((20 + 20 + 10) / 3d, TelemetryMetrics.RttVariationMs(samples)!.Value, 6);
        Assert.Equal(10, TelemetryMetrics.RttVariationMs(samples, t0.AddSeconds(4))!.Value, 6);
        Assert.Equal(10, TelemetryMetrics.RttVariationMs(samples, maxPoints: 2)!.Value, 6);
        Assert.Null(TelemetryMetrics.RttVariationMs([samples[0]]));
        Assert.Null(TelemetryMetrics.RttVariationMs(samples, t0.AddSeconds(9)));
    }

    [Fact]
    public void Raw_loss_uses_active_sending_and_receiving_paths_and_combines_both_directions()
    {
        var paths = new[]
        {
            new EnginePathSnapshot(0, true, true, false, 68, 0.001, 0.20, 10, 10),
            new EnginePathSnapshot(1, true, true, false, 70, 0.002, 0.30, 10, 10),
            new EnginePathSnapshot(2, false, true, false, 80, 0.90, 0.10, 10, 10), // sends no traffic; inbound still counts
            new EnginePathSnapshot(3, true, false, false, 80, null, null, 10, 10), // no loss figure: unknown, not zero
            new EnginePathSnapshot(4, false, false, false, 90, 0.80, 0.80, 10, 10) // idle: contributes nothing
        };
        var telemetry = new EngineTelemetry(70, 65, 0, 50, 1449, 0, 0, 0, 0, 100, 100, true, null, paths);

        var raw = TelemetryMetrics.RawLoss(telemetry);

        Assert.Equal(0.15, raw.OutboundPercent!.Value, 6);
        Assert.Equal(20.0, raw.InboundPercent!.Value, 6);
        Assert.Equal((1 - (1 - 0.0015) * (1 - 0.20)) * 100, raw.CombinedPercent!.Value, 6);

        var outboundOnly = new EngineTelemetry(70, 65, 0, 50, 1449, 0, 0, 0, 0, 100, 100, true, null,
            [new EnginePathSnapshot(0, true, false, false, 70, 0.02, null, 1, 1)]);
        var onlyOut = TelemetryMetrics.RawLoss(outboundOnly);
        Assert.Equal(2.0, onlyOut.OutboundPercent!.Value, 6);
        Assert.Null(onlyOut.InboundPercent);
        Assert.Equal(2.0, onlyOut.CombinedPercent!.Value, 6);

        Assert.Equal(new RawLossSummary(null, null, null), TelemetryMetrics.RawLoss(null));
    }
}
