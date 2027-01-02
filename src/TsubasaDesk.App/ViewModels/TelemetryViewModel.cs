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
    string OutLossText,
    string InLossText,
    double Quality);

/// <summary>
/// Presentation state for the live telemetry page. It deliberately uses only
/// fields returned by the official Yamabiko 314.75 /status endpoint, plus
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
    private IReadOnlyList<double> _upRateHistory = [];
    private IReadOnlyList<TelemetryTrackRow> _tracks = [];

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<double> RateHistory => _rateHistory;
    public IReadOnlyList<double> UpRateHistory => _upRateHistory;
    public IReadOnlyList<TelemetryTrackRow> Tracks => _tracks;
    public bool IsConnected => _snapshot.Phase == EnginePhase.Running && _snapshot.Secured && _snapshot.Telemetry is not null;

    public string SubtitleText => _profile is null
        ? "尚未选择节点"
        : $"{_profile.Name} · {_profile.Endpoint} · 每 2 秒刷新";

    public string TransportChipText => _profile?.TransportBadge ?? "—";
    public string TransportValueText => _profile is null
        ? "—"
        : TunnelProfile.NormalizeTransport(_profile.Transport).ToUpperInvariant();
    public string ServerCoreChipText => string.IsNullOrWhiteSpace(_profile?.ServerCore)
        ? "服务端核心未知"
        : $"服务端 {_profile.ServerCore}";
    public Visibility ServerCoreChipVisibility => Visibility.Visible;
    public string ServerCoreNoticeText => _profile is { } profile
        ? EngineCompatibility.ServerCoreNotice(profile.ServerCore, _snapshot.ControlVersion) ?? ""
        : "";
    public Visibility ServerCoreNoticeVisibility =>
        string.IsNullOrEmpty(ServerCoreNoticeText) ? Visibility.Collapsed : Visibility.Visible;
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
    private RawLossSummary RawLoss => TelemetryMetrics.RawLoss(IsConnected ? _snapshot.Telemetry : null);
    public string RawLossValueText => RawLoss.CombinedPercent is { } value ? $"{value:0.0}%" : "—";
    public string RawLossDetailText
    {
        get
        {
            var raw = RawLoss;
            if (raw.OutboundPercent is null && raw.InboundPercent is null)
            {
                if (!IsConnected) return "连接后显示";
                return _profile is { Paths: <= 1 }
                    ? "单路径连接不返回原始丢包"
                    : "尚未收到逐路径原始丢包样本";
            }
            return $"发送 ↑ {Part(raw.OutboundPercent)} · 接收 ↓ {Part(raw.InboundPercent)}";
        }
    }
    public bool RawLossHigh => RawLoss.CombinedPercent is > 1.0;

    public string InboundLossText
    {
        get
        {
            if (!IsConnected || FecEnabled == false || _snapshot.Telemetry is not { } telemetry) return "—";
            return $"{Math.Max(0, telemetry.LossPercent):0.00}%";
        }
    }
    public bool InboundLossHigh => IsConnected && FecEnabled != false && _snapshot.Telemetry is { } telemetry
        && telemetry.LossPercent > 1.0;
    public string InboundLossNote
    {
        get
        {
            if (!IsConnected) return "连接后显示";
            if (FecEnabled == false) return "FEC 已关闭 · 无核心估计";
            return "核心估计 · 非 FEC 后残余";
        }
    }

    /// <summary>
    /// Yamabiko 314.75's stats.delivered/recovered only count link-layer
    /// datagrams. Capable exits carry TCP as streams and repair those in a
    /// separate layer whose rebuilt counter is not part of /status; showing
    /// "0 包" for that traffic would be false precision.
    /// </summary>
    public string RecoveredText => IsConnected && _snapshot.Telemetry is { } telemetry
        && (telemetry.Delivered > 0 || telemetry.Recovered > 0)
        ? $"{Math.Max(0, telemetry.Recovered).ToString("N0", CultureInfo.InvariantCulture)} 包"
        : "—";
    public string RecoveredNote
    {
        get
        {
            if (!IsConnected || _snapshot.Telemetry is not { } telemetry) return "连接后显示";
            if (telemetry.Delivered <= 0 && telemetry.Recovered <= 0)
                return telemetry.BytesUp > 0 || telemetry.BytesDown > 0 ? "TCP 流不计入此数" : "等待数据报流量";
            if (telemetry.Recovered > 0 && telemetry.Delivered > 0)
                return $"占数据报交付 {Math.Min(100d, telemetry.Recovered * 100d / telemetry.Delivered):0.0}%";
            return telemetry.Recovered > 0 ? "已由 FEC 重建" : "数据报暂无重建";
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
    public string DeliveredCaption
    {
        get
        {
            if (!IsConnected || _snapshot.Telemetry is not { } telemetry) return "数据报交付 —";
            return telemetry.Delivered > 0 || telemetry.Recovered > 0
                ? $"数据报已交付 {Math.Max(0, telemetry.Delivered).ToString("N0", CultureInfo.InvariantCulture)} 包"
                : "数据报交付 —";
        }
    }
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
    public Visibility TracksVisibility => _tracks.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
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

        var nextUpRates = IsConnected
            ? TelemetryMetrics.UpRateHistory(samples, connectedSince)
            : Array.Empty<double>();
        var upRatesChanged = !_upRateHistory.SequenceEqual(nextUpRates);
        if (upRatesChanged) _upRateHistory = nextUpRates;

        var nextTracks = BuildTracks();
        var tracksChanged = !_tracks.SequenceEqual(nextTracks);
        if (tracksChanged) _tracks = nextTracks;

        OnPropertyChanged(string.Empty);
        if (ratesChanged) OnPropertyChanged(nameof(RateHistory));
        if (upRatesChanged) OnPropertyChanged(nameof(UpRateHistory));
        if (tracksChanged) OnPropertyChanged(nameof(Tracks));
    }

    private IReadOnlyList<TelemetryTrackRow> BuildTracks()
    {
        if (!IsConnected || _snapshot.Telemetry is not { } telemetry) return [];
        var rows = new List<TelemetryTrackRow>(telemetry.Paths.Count);
        foreach (var path in telemetry.Paths)
        {
            var active = (path.Active || path.ActiveIn) && !path.Dead;
            var outLoss = path.Loss is { } value ? Math.Clamp(value, 0d, 1d) : (double?)null;
            var inLoss = path.LossIn is { } valueIn ? Math.Clamp(valueIn, 0d, 1d) : (double?)null;
            // The quality bar reflects the same two directions the official line
            // score uses, so a fast download with high inbound raw loss does not
            // look like a perfect path.
            var combined = outLoss is null && inLoss is null
                ? (double?)null
                : 1d - (1d - (outLoss ?? 0d)) * (1d - (inLoss ?? 0d));
            var quality = path.Dead ? 0d : combined is { } fraction ? 1d - fraction : 0d;
            rows.Add(new TelemetryTrackRow(
                $"轨道 {path.Id + 1}",
                path.Dead ? "不可达" : active ? "活跃" : "备用",
                active,
                path.RttMs > 0 ? $"{path.RttMs:0} ms" : "—",
                outLoss is { } outKnown ? $"{outKnown * 100d:0.0}%" : "—",
                inLoss is { } inKnown ? $"{inKnown * 100d:0.0}%" : "—",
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

    private static string Part(double? percent) => percent is { } value ? $"{value:0.0}%" : "—";

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
