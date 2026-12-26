using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using TsubasaDesk.Core.Diagnostics;
using TsubasaDesk.Core.Engine;
using TsubasaDesk.Core.Models;

namespace TsubasaDesk.App.ViewModels;

public sealed record TelemetryTrackRow(
    string Label,
    string StateText,
    bool IsActive,
    string RttText,
    string LossText,
    double Quality);

/// <summary>
/// Presentation state for the live telemetry page. It deliberately uses only
/// fields returned by the official Yamabiko 312.25 /status endpoint, plus
/// local rate/variation calculations from the existing two-second samples.
/// </summary>
public sealed class TelemetryViewModel : INotifyPropertyChanged
{
    private EngineSnapshot _snapshot = new(EnginePhase.Idle, false, "", "", 0, 0, 0, 0, "", "", null);
    private TunnelProfile? _profile;
    private IReadOnlyList<ConnectionSample> _samples = [];
    private DateTimeOffset? _connectedSince;
    private DateTimeOffset _now;
    private IReadOnlyList<double> _rateHistory = [];
    private IReadOnlyList<TelemetryTrackRow> _tracks = [];

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<double> RateHistory => _rateHistory;
    public IReadOnlyList<TelemetryTrackRow> Tracks => _tracks;
    public bool IsConnected => _snapshot.Phase == EnginePhase.Running && _snapshot.Secured && _snapshot.Telemetry is not null;

    public string SubtitleText => _profile is null
        ? "尚未选择节点"
        : $"{_profile.Name} · {_profile.Endpoint} · 每 2 秒刷新";

    public string TransportChipText => _profile?.TransportBadge ?? "—";
    public string TransportValueText => _profile is null
        ? "—"
        : TunnelProfile.NormalizeTransport(_profile.Transport).ToUpperInvariant();
    public string ServerCoreChipText => string.IsNullOrWhiteSpace(_profile?.ServerCore) ? "" : $"服务端 {_profile.ServerCore}";
    public Visibility ServerCoreChipVisibility =>
        string.IsNullOrWhiteSpace(_profile?.ServerCore) ? Visibility.Collapsed : Visibility.Visible;
    public string ConnectionChipText => IsConnected
        ? $"已连接 · {ConnectedDurationText}"
        : _snapshot.Phase switch
        {
            EnginePhase.Starting => "正在启动核心",
            EnginePhase.Running => "正在握手",
            EnginePhase.Stopping => "正在断开",
            EnginePhase.Faulted => "连接异常",
            _ => "未连接"
        };

    public string ScoreGrade => IsConnected && _snapshot.Telemetry?.Score is int score
        ? score >= 90 ? "A" : score >= 80 ? "B" : score >= 70 ? "C" : "D"
        : "—";
    public string ScoreNumberText => IsConnected && _snapshot.Telemetry?.Score is int score
        ? score.ToString(CultureInfo.InvariantCulture)
        : "—";
    public string ScoreStatusText => IsConnected && _snapshot.Telemetry?.Score is int score
        ? score >= 90 ? "链路优秀" : score >= 80 ? "链路良好" : score >= 70 ? "链路一般" : "链路偏弱"
        : "等待评分";
    public string RttVariationText
    {
        get
        {
            if (!IsConnected) return "—";
            var variation = TelemetryMetrics.RttVariationMs(_samples, _connectedSince);
            return variation is { } value ? $"+{value:0} ms" : "—";
        }
    }

    public string ResidualLossText
    {
        get
        {
            if (!IsConnected || FecEnabled == false || _snapshot.Telemetry is not { } telemetry) return "—";
            return $"{Math.Max(0, telemetry.LossPercent):0.00}%";
        }
    }
    public bool ResidualLossHigh => IsConnected && FecEnabled != false && _snapshot.Telemetry is { } telemetry
        && telemetry.LossPercent > FecTargetPercent + 0.0001;
    public string ResidualLossNote => FecEnabled == false
        ? "FEC 已关闭 · 残余丢包不可用"
        : $"FEC 后 · 目标 ≤ {FecTargetPercent:0.###}%";
    public string RecoveredText => IsConnected && _snapshot.Telemetry is { } telemetry
        ? $"{Math.Max(0, telemetry.Recovered).ToString("N0", CultureInfo.InvariantCulture)} 包"
        : "—";
    public string RecoveredNote
    {
        get
        {
            if (!IsConnected || _snapshot.Telemetry is not { } telemetry) return "已由 FEC 重建";
            if (telemetry.Recovered > 0 && telemetry.Delivered > 0)
                return $"占已交付 {Math.Min(100d, telemetry.Recovered * 100d / telemetry.Delivered):0.0}%";
            return telemetry.Recovered > 0 ? "已由 FEC 重建" : "当前会话暂无重建";
        }
    }
    public string BandwidthText => IsConnected && _snapshot.Telemetry is { BtlBwMbps: > 0 } telemetry
        ? $"{telemetry.BtlBwMbps:0.0} Mbps"
        : "—";

    public string RateDownText => RateNow().Down is { } down ? FormatRate(down) : "—";
    public string RateUpText => RateNow().Up is { } up ? FormatRate(up) : "—";

    public string RttValueText => IsConnected && _snapshot.Telemetry is { RttMs: > 0 } telemetry
        ? $"{FormatRtt(telemetry.RttMs)} ms"
        : "—";
    public string MinRttCaption => IsConnected && _snapshot.Telemetry is { MinRttMs: > 0 } telemetry
        ? $"最低 {FormatRtt(telemetry.MinRttMs)} ms"
        : "最低 —";
    public string MaxWireCaption => IsConnected && _snapshot.Telemetry is { MaxWire: > 0 } telemetry
        ? $"最大线载荷 {telemetry.MaxWire} B"
        : "最大线载荷 —";
    public string DownText => IsConnected && _snapshot.Telemetry is { } telemetry
        ? FormatBytes(telemetry.BytesDown)
        : "—";
    public string UpText => IsConnected && _snapshot.Telemetry is { } telemetry
        ? FormatBytes(telemetry.BytesUp)
        : "—";
    public string DeliveredCaption => IsConnected && _snapshot.Telemetry is { } telemetry
        ? $"已交付 {Math.Max(0, telemetry.Delivered).ToString("N0", CultureInfo.InvariantCulture)} 包"
        : "已交付 —";
    public string RuntimeCaption => IsConnected && _connectedSince is not null
        ? $"运行 {ConnectedDurationText}"
        : "运行 —";
    public string ConnectedDurationText
    {
        get
        {
            if (!IsConnected || _connectedSince is not { } since) return "—";
            var elapsed = _now - since;
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
            return $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        }
    }

    public string TracksSummaryText => !IsConnected
        ? "—"
        : _tracks.Count == 0
            ? "等待核心返回路径"
            : $"{_tracks.Count(t => t.IsActive)}/{_tracks.Count} 条活跃";
    public Visibility TracksEmptyVisibility => _tracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string TracksEmptyText
    {
        get
        {
            if (!IsConnected) return "连接并完成安全握手后显示多路径轨道。";
            if (_profile is { Paths: <= 1 }) return "当前节点为单路径连接；核心只对多路径会话返回逐轨道遥测。";
            return "核心暂未返回 paths 明细，等待下一次 /status 更新。";
        }
    }

    private bool? FecEnabled => _profile?.Fec;
    private double FecTargetPercent => Math.Clamp((_profile?.FecTarget ?? 0.001) * 100d, 0d, 100d);

    /// <summary>Called by MainViewModel whenever the snapshot or the current sample list changes.</summary>
    public void Update(
        EngineSnapshot snapshot,
        TunnelProfile? profile,
        IReadOnlyList<ConnectionSample> samples,
        DateTimeOffset? connectedSince,
        DateTimeOffset now)
    {
        _snapshot = snapshot;
        _profile = profile;
        _samples = samples;
        _connectedSince = connectedSince;
        _now = now;

        var nextRates = IsConnected
            ? TelemetryMetrics.DownRateHistory(samples, connectedSince)
            : Array.Empty<double>();
        var ratesChanged = !_rateHistory.SequenceEqual(nextRates);
        if (ratesChanged) _rateHistory = nextRates;

        var nextTracks = BuildTracks();
        var tracksChanged = !_tracks.SequenceEqual(nextTracks);
        if (tracksChanged) _tracks = nextTracks;

        OnPropertyChanged(string.Empty);
        if (ratesChanged) OnPropertyChanged(nameof(RateHistory));
        if (tracksChanged) OnPropertyChanged(nameof(Tracks));
    }

    private IReadOnlyList<TelemetryTrackRow> BuildTracks()
    {
        if (!IsConnected || _snapshot.Telemetry is not { } telemetry) return [];
        var rows = new List<TelemetryTrackRow>(telemetry.Paths.Count);
        foreach (var path in telemetry.Paths)
        {
            var active = (path.Active || path.ActiveIn) && !path.Dead;
            var rawLoss = path.Loss ?? path.LossIn;
            var loss = rawLoss is { } value ? Math.Clamp(value, 0d, 1d) : (double?)null;
            var quality = path.Dead ? 0d : loss is { } fraction ? 1d - fraction : 0d;
            rows.Add(new TelemetryTrackRow(
                $"轨道 {path.Id + 1}",
                path.Dead ? "不可达" : active ? "活跃" : "备用",
                active,
                path.RttMs > 0 ? $"{path.RttMs:0} ms" : "—",
                loss is { } known ? $"{known * 100d:0.0}%" : "—",
                Math.Clamp(quality, 0d, 1d)));
        }
        return rows;
    }

    private (double? Down, double? Up) RateNow()
    {
        if (!IsConnected) return (null, null);
        return TelemetryMetrics.LatestRates(_samples, _connectedSince);
    }

    private static string FormatRtt(double ms) =>
        (ms >= 10 ? ms.ToString("0", CultureInfo.InvariantCulture) : ms.ToString("0.0", CultureInfo.InvariantCulture));

    private static string FormatRate(double bytesPerSecond)
    {
        if (!double.IsFinite(bytesPerSecond) || bytesPerSecond < 0) return "—";
        if (bytesPerSecond < 1024) return $"{bytesPerSecond:0} B/s";
        if (bytesPerSecond < 1024 * 1024) return $"{bytesPerSecond / 1024:0.0} KB/s";
        return $"{bytesPerSecond / (1024 * 1024):0.0} MB/s";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes} B" : $"{value:0.0} {units[unit]}";
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
