using System.Collections.ObjectModel;
using System.IO;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using TsubasaDesk.Core.Engine;
using TsubasaDesk.Core.Models;
using TsubasaDesk.Core.Networking;
using TsubasaDesk.Core.Security;
using TsubasaDesk.Core.Storage;

namespace TsubasaDesk.App.ViewModels;

/// <summary>Presentation state for the single-window Tsubasa Desk dashboard.</summary>
public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly ProfileRepository _repository;
    private readonly YamabikoEngine _engine;
    private readonly DispatcherTimer _timer;
    private TunnelProfile? _selected;
    private EngineSnapshot _snapshot = new(EnginePhase.Idle, false, "", "", 0, 0, 0, 0, "", "", null);
    private bool _suppressPersist;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string, bool>? Notice;

    public ObservableCollection<TunnelProfile> Profiles { get; } = [];
    public string DataDirectory { get; }
    public string EngineVersion => "Yamabiko 310.34";

    public MainViewModel()
    {
        DataDirectory = ProfileStore.DefaultDirectory();
        _repository = new ProfileRepository(new ProfileStore(DataDirectory, new DpapiProtector()));
        var binary = Path.Combine(AppContext.BaseDirectory, "engine", "yamabiko.exe");
        _engine = new YamabikoEngine(binary, Path.Combine(DataDirectory, "runtime"));
        Reload(_repository.State.SelectedId);
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(260) };
        _timer.Tick += (_, _) => PollEngine();
        _timer.Start();
    }

    public TunnelProfile? SelectedProfile
    {
        get => _selected;
        set
        {
            if (ReferenceEquals(_selected, value)) return;
            // The engine is bound to the selected profile while active.
            if (_engine.IsActive && _selected is not null && value is not null && value.Id != _selected.Id)
            {
                OnPropertyChanged();
                return;
            }
            _selected = value;
            if (!_suppressPersist && value is not null)
            {
                try { _repository.Select(value.Id); }
                catch (Exception ex) { ReportStorageFailure("无法记住当前节点", ex); }
            }
            OnPropertyChanged();
            OnPropertyChanged(string.Empty);
        }
    }

    private void Reload(string? selectId = null)
    {
        _suppressPersist = true;
        try
        {
            _selected = null;
            Profiles.Clear();
            foreach (var p in _repository.State.Profiles) Profiles.Add(p);
            _selected = Profiles.FirstOrDefault(p => p.Id == selectId) ?? Profiles.FirstOrDefault(p => p.Id == _repository.State.SelectedId) ?? Profiles.FirstOrDefault();
        }
        finally { _suppressPersist = false; }
        OnPropertyChanged(string.Empty);
    }

    private void PollEngine()
    {
        var next = _engine.Snapshot();
        if (next.Phase == _snapshot.Phase && next.Secured == _snapshot.Secured && next.BytesUp == _snapshot.BytesUp &&
            next.BytesDown == _snapshot.BytesDown && next.RttMs == _snapshot.RttMs && next.LossPercent == _snapshot.LossPercent &&
            next.Error == _snapshot.Error && next.Problem == _snapshot.Problem && next.ProxyAddress == _snapshot.ProxyAddress) return;
        _snapshot = next;
        OnPropertyChanged(string.Empty);
    }

    public async Task ToggleConnectionAsync()
    {
        if (_snapshot.Phase == EnginePhase.Stopping) return;
        if (_engine.IsActive)
        {
            await _engine.StopAsync();
            PollEngine();
            Notice?.Invoke("连接已断开，本地代理端口已关闭。", false);
            return;
        }
        if (SelectedProfile is null) return;
        try
        {
            await _engine.StartAsync(SelectedProfile.Clone());
            PollEngine();
        }
        catch (Exception ex)
        {
            PollEngine();
            Notice?.Invoke(string.IsNullOrWhiteSpace(ex.Message) ? "无法启动连接。" : ex.Message, true);
        }
    }

    public void Upsert(TunnelProfile profile)
    {
        try
        {
            var saved = _repository.Upsert(profile);
            Reload(saved.Id);
            Notice?.Invoke($"节点「{saved.Name}」已保存到本机。", false);
        }
        catch (Exception ex) { ReportStorageFailure("无法保存节点", ex); }
    }

    public bool UpdateSelected(TunnelProfile edited)
    {
        if (!CanModify) return false;
        try
        {
            if (!_repository.Update(edited)) return false;
            Reload(edited.Id);
            Notice?.Invoke("节点配置已更新。", false);
            return true;
        }
        catch (Exception ex) { ReportStorageFailure("无法保存节点配置", ex); return false; }
    }

    public bool RenameSelected(string name)
    {
        if (!CanModify || SelectedProfile is null) return false;
        try
        {
            if (!_repository.Rename(SelectedProfile.Id, name)) return false;
            Reload(SelectedProfile.Id);
            Notice?.Invoke("节点已重命名。", false);
            return true;
        }
        catch (Exception ex) { ReportStorageFailure("无法重命名节点", ex); return false; }
    }

    public bool DeleteSelected()
    {
        if (!CanModify || SelectedProfile is null) return false;
        var name = SelectedProfile.Name;
        try
        {
            _repository.Delete(SelectedProfile.Id);
            Reload();
            Notice?.Invoke($"节点「{name}」已移除。", false);
            return true;
        }
        catch (Exception ex) { ReportStorageFailure("无法移除节点", ex); return false; }
    }

    private void ReportStorageFailure(string action, Exception ex)
    {
        var reason = ex is UnauthorizedAccessException ? "没有写入数据目录的权限" : ex.Message;
        Notice?.Invoke($"{action}：{reason}。请检查数据目录 {DataDirectory} 的写入权限。", true);
    }

    public string? CopySelectedLink()
    {
        if (SelectedProfile is null) return null;
        var link = LinkCodec.Encode(SelectedProfile);
        try { Clipboard.SetText(link); }
        catch (Exception) { Notice?.Invoke("暂时无法访问剪贴板，请稍后重试。", true); return null; }
        Notice?.Invoke("分享链接已复制，请把它当作密码妥善保管。", false);
        return link;
    }

    private bool IsBusy => _snapshot.Phase is EnginePhase.Starting or EnginePhase.Stopping;
    public bool CanConnect => SelectedProfile is not null && _snapshot.Phase != EnginePhase.Stopping;
    public bool CanModify => SelectedProfile is not null && !_engine.IsActive;
    public bool IsEngineActive => _engine.IsActive;
    public Visibility MainVisibility => SelectedProfile is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => SelectedProfile is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ConnectVisibility => IsActive && _snapshot.Phase != EnginePhase.Faulted ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IdleConnectVisibility => IsActive && _snapshot.Phase != EnginePhase.Faulted ? Visibility.Collapsed : Visibility.Visible;
    public string NodeCountText => Profiles.Count == 1 ? "1 个节点" : $"{Profiles.Count} 个节点";
    public string DetailSummary => SelectedProfile is null ? "" : SelectedProfile.ServerCountText + " · 本地代理";
    public bool IsActive => _snapshot.Phase is EnginePhase.Starting or EnginePhase.Running or EnginePhase.Stopping;
    public string ConnectLabel => _snapshot.Phase == EnginePhase.Stopping ? "正在断开…" : _snapshot.Phase == EnginePhase.Starting ? "取消连接" : "断开连接";
    public string IdleConnectLabel => _snapshot.Phase == EnginePhase.Starting ? "正在连接…" : "连接节点";
    public bool CanPressConnect => CanConnect && _snapshot.Phase != EnginePhase.Starting;

    public string StatusLabel => _snapshot.Phase switch
    {
        EnginePhase.Starting => "正在连接",
        EnginePhase.Running when _snapshot.Secured => "已保护",
        EnginePhase.Running => "握手中",
        EnginePhase.Stopping => "正在断开",
        EnginePhase.Faulted => "连接异常",
        _ => "未连接"
    };

    public string HeroStatus => _snapshot.Phase switch
    {
        EnginePhase.Starting => "正在建立安全通道",
        EnginePhase.Running when _snapshot.Secured => "加密隧道已连通",
        EnginePhase.Running => "正在与远端握手",
        EnginePhase.Stopping => "正在关闭连接",
        EnginePhase.Faulted => "连接核心未就绪",
        _ => "静候起飞"
    };

    public string HeroTitle => _snapshot.Phase switch
    {
        EnginePhase.Starting => "正在建立安全通道…",
        EnginePhase.Running when _snapshot.Secured => "连接已保护",
        EnginePhase.Running => "正在握手…",
        EnginePhase.Stopping => "正在安全收尾…",
        EnginePhase.Faulted => "连接未能建立",
        _ => "准备起飞"
    };

    public string HeroSubtitle
    {
        get
        {
            var name = SelectedProfile?.Name ?? "当前节点";
            return _snapshot.Phase switch
            {
                EnginePhase.Starting => $"正在通过 {name} 协商加密通道，请稍候。",
                EnginePhase.Running when _snapshot.Secured => $"代理流量正通过 {name} 加密传输，本地端口已就绪。",
                EnginePhase.Running => "连接核心已启动，正在等待远端节点确认安全会话。",
                EnginePhase.Stopping => "正在关闭本地代理并停止连接核心。",
                EnginePhase.Faulted => string.IsNullOrWhiteSpace(_snapshot.Error) ? "请检查节点配置后重试，或查看下方提示。" : _snapshot.Error,
                _ => "点击「连接节点」，流量将沿着加密通道轻盈抵达。"
            };
        }
    }

    public Brush StatusBrush => new SolidColorBrush((Color)ColorConverter.ConvertFromString(_snapshot.Phase switch
    {
        EnginePhase.Running when _snapshot.Secured => "#45E0C0",
        EnginePhase.Running => "#F7B955",
        EnginePhase.Starting => "#5B9DFF",
        EnginePhase.Faulted => "#FB7185",
        EnginePhase.Stopping => "#F7B955",
        _ => "#7C8FA9"
    }));

    public Brush HeroAccentBrush => new SolidColorBrush((Color)ColorConverter.ConvertFromString(_snapshot.Phase switch
    {
        EnginePhase.Running when _snapshot.Secured => "#45E0C0",
        EnginePhase.Running => "#F7B955",
        EnginePhase.Starting => "#68B5FF",
        EnginePhase.Faulted => "#FB7185",
        EnginePhase.Stopping => "#F7B955",
        _ => "#62D9EF"
    }));

    public Brush HeroAccentSoftBrush => new SolidColorBrush((Color)ColorConverter.ConvertFromString(_snapshot.Phase switch
    {
        EnginePhase.Running when _snapshot.Secured => "#2645E0C0",
        EnginePhase.Running => "#24F7B955",
        EnginePhase.Starting => "#2468B5FF",
        EnginePhase.Faulted => "#24FB7185",
        EnginePhase.Stopping => "#24F7B955",
        _ => "#224DB5F2"
    }));

    public Brush HeroIconGradientEnd => new SolidColorBrush((Color)ColorConverter.ConvertFromString(_snapshot.Phase switch
    {
        EnginePhase.Faulted => "#FB7185",
        EnginePhase.Stopping or EnginePhase.Running when !_snapshot.Secured => "#F7B955",
        _ => "#8B8CFF"
    }));

    public string RttText => _snapshot.Phase == EnginePhase.Running && _snapshot.Secured && _snapshot.RttMs > 0
        ? (_snapshot.RttMs >= 10 ? Math.Round(_snapshot.RttMs).ToString("0") : _snapshot.RttMs.ToString("0.0"))
        : "—";
    public string LossText => _snapshot.Phase == EnginePhase.Running && _snapshot.Secured ? $"{_snapshot.LossPercent:0.0}%" : "—";
    public string DownText => _snapshot.Phase == EnginePhase.Running && _snapshot.Secured ? HumanBytes(_snapshot.BytesDown) : "—";
    public string UpText => _snapshot.Phase == EnginePhase.Running && _snapshot.Secured ? HumanBytes(_snapshot.BytesUp) : "—";
    public string ProxyText => _snapshot.Phase == EnginePhase.Running && _snapshot.Secured
        ? _snapshot.ProxyAddress
        : _snapshot.Phase == EnginePhase.Running ? "等待隧道就绪…"
        : _snapshot.Phase == EnginePhase.Starting ? "正在启动核心…"
        : _snapshot.Phase == EnginePhase.Faulted ? "代理不可用"
        : "连接后可用";
    public string ProxyHint => _snapshot.Phase == EnginePhase.Running && _snapshot.Secured
        ? $"本机应用可将 SOCKS5 / HTTP 代理设为 {_snapshot.ProxyAddress}，仅代理主动配置的流量。"
        : _snapshot.Phase == EnginePhase.Running
            ? "核心已启动，正在与节点握手；加密隧道就绪后才会提供可用的本地代理。"
            : _snapshot.Phase == EnginePhase.Starting
                ? "正在启动核心并准备隧道；握手完成后才会公布本地代理地址。"
                : _snapshot.Phase == EnginePhase.Faulted
                    ? "核心已停止，本地代理当前不可用。请检查错误信息或核心日志后重试。"
                    : "连接后自动提供 SOCKS5 / HTTP 本地代理，无需管理员权限，也不会接管系统全部流量。";
    public string VersionText => string.IsNullOrEmpty(_snapshot.ControlVersion) ? "核心待命" : $"核心 v{_snapshot.ControlVersion}";
    public string TunnelSummary => SelectedProfile is null ? "" : $"{SelectedProfile.Transport.ToUpperInvariant()} · {SelectedProfile.FecStateText} FEC · {SelectedProfile.ObfsStateText} TLS";

    private static string HumanBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes} B" : $"{value:0.0} {units[unit]}";
    }

    public async ValueTask DisposeAsync()
    {
        _timer.Stop();
        await _engine.DisposeAsync();
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
