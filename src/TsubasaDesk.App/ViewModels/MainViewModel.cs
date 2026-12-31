using System.Collections.ObjectModel;
using System.IO;
using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using TsubasaDesk.Core.Diagnostics;
using TsubasaDesk.Core.Engine;
using TsubasaDesk.Core.Models;
using TsubasaDesk.Core.Networking;
using TsubasaDesk.Core.Routing;
using TsubasaDesk.Core.Security;
using TsubasaDesk.Core.Settings;
using TsubasaDesk.Core.Storage;
using TsubasaDesk.Core.Updates;

namespace TsubasaDesk.App.ViewModels;

public enum MainPage
{
    Run,
    Nodes,
    Settings
}

/// <summary>Presentation state for the single-window Tsubasa Desk dashboard.</summary>
public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly ProfileRepository _repository;
    private IEngineSession _engine;
    private readonly SystemProxyManager _systemProxy;
    private readonly ConnectionRepairService _repairService;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _reconnectTimer;
    private readonly DispatcherTimer _healthTimer;
    private readonly TunnelHealthProbe _healthProbe = new();
    private readonly SubscriptionClient _subscriptionClient = new();
    private readonly RoutingRuleStore _routingRuleStore;
    private RoutingRuleSet _routingRules = RoutingRuleSet.Empty;
    private readonly HealthFailureTracker _healthFailures = new();
    private readonly HashSet<string> _failedFailoverIds = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly string _appVersion;
    private TunnelProfile? _selected;
    private EngineSnapshot _snapshot = new(EnginePhase.Idle, false, "", "", 0, 0, 0, 0, "", "", null);
    private string _systemProxyMessage = "";
    private bool _proxyAttempted;
    private DateTimeOffset _lastTrafficLog;
    private bool _suppressPersist;
    private string? _activeProfileId;
    private bool _switching;
    private bool _reconciling;
    private bool _disposeStarted;
    private Task? _reconcileTask;
    private bool _autoReconnectEnabled = true;
    private bool _userWantsConnected;
    private bool _reconnectInProgress;
    private bool _reconnectAgain;
    private bool _autoRetryExhausted;
    private bool _healthProbeRunning;
    private int _reconnectAttempt;
    private string _reconnectReason = "";
    private DateTimeOffset _snapshotSince = DateTimeOffset.UtcNow;
    private DateTimeOffset _healthySince = DateTimeOffset.MinValue;
    private DateTimeOffset _lastHistorySampleAt = DateTimeOffset.MinValue;
    private bool _failoverSelection;
    private MainPage _page = MainPage.Run;
    private DateTimeOffset _lastTelemetryClockTick = DateTimeOffset.MinValue;
    private EngineConnectionMode _connectionMode = EngineConnectionMode.SystemProxy;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string, bool>? Notice;

    public ObservableCollection<TunnelProfile> Profiles { get; } = [];
    public string DataDirectory { get; }
    public AppLog Log { get; }
    public EngineUpdateService EngineUpdates { get; }
    public AppUpdateService AppUpdates { get; }
    public NodeTestService NodeTests { get; }
    public ConnectionTimeline Timeline { get; } = new();
    public TelemetryViewModel Telemetry { get; }
    public string AppVersion => _appVersion;
    public string AppVersionText { get; }
    public string SelectedNodeName => SelectedProfile?.Name ?? "—";
    public MainPage CurrentPage => _page;
    public Visibility RunPageVisibility => _page == MainPage.Run ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NodesPageVisibility => _page == MainPage.Nodes ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SettingsPageVisibility => _page == MainPage.Settings ? Visibility.Visible : Visibility.Collapsed;
    public string PageTitle => _page switch { MainPage.Run => "运行", MainPage.Nodes => "节点", _ => "设置" };
    public string PageSubtitle => _page switch
    {
        MainPage.Run => "链路状态总览",
        MainPage.Nodes => "线路选择与连接详情",
        _ => "连接 / 通用 / 关于"
    };

    public void SetPage(MainPage page)
    {
        if (_page == page) return;
        _page = page;
        _lastTelemetryClockTick = DateTimeOffset.MinValue;
        OnPropertyChanged(nameof(CurrentPage));
        OnPropertyChanged(nameof(RunPageVisibility));
        OnPropertyChanged(nameof(NodesPageVisibility));
        OnPropertyChanged(nameof(SettingsPageVisibility));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageSubtitle));
        UpdateTelemetry();
    }

    public EngineConnectionMode ConnectionMode => _connectionMode;
    public string ConnectionModeLabel => _connectionMode == EngineConnectionMode.Tun ? "TUN 全流量" : "系统代理";
    public string ConnectionModeDescription => _connectionMode == EngineConnectionMode.Tun
        ? "由管理员核心接管路由与 DNS；需要 UAC，不使用系统代理。"
        : "免管理员；通过本地 SOCKS/HTTP 入口并按节点设置接管系统代理。";

    public void SetConnectionMode(EngineConnectionMode mode)
    {
        if (_connectionMode == mode) return;
        _connectionMode = mode;
        OnPropertyChanged(nameof(ConnectionMode));
        OnPropertyChanged(nameof(ConnectionModeLabel));
        OnPropertyChanged(nameof(ConnectionModeDescription));
        OnPropertyChanged(string.Empty);
    }

    private IEngineSession CreateEngineSession(string binary) =>
        new EngineSessionCoordinator(binary, Path.Combine(DataDirectory, "runtime"), DataDirectory,
            Path.Combine(AppContext.BaseDirectory, "TsubasaDesk.exe"), Log);
    public bool AutoSystemProxyEnabled
    {
        get => SelectedProfile?.AutoSystemProxy ?? true;
        set
        {
            if (SelectedProfile is null || SelectedProfile.AutoSystemProxy == value) return;
            if (!CanModify) { OnPropertyChanged(); return; }
            try
            {
                var edited = SelectedProfile.Clone();
                edited.AutoSystemProxy = value;
                if (!_repository.Update(edited)) { OnPropertyChanged(); return; }
                Reload(edited.Id);
                Log.Info(value
                    ? $"已为节点「{edited.Name}」开启自动接管 Windows 系统代理。"
                    : $"已为节点「{edited.Name}」关闭自动系统代理，仅保留本地代理端口。");
            }
            catch (Exception ex)
            {
                Log.Error($"保存自动系统代理设置失败：{ex.Message}");
                ReportStorageFailure("无法保存自动系统代理设置", ex);
                OnPropertyChanged();
            }
        }
    }
    public bool BypassMainlandEnabled
    {
        get => SelectedRoutingMode == ProfileRoutingMode.Rule;
        set
        {
            if (SelectedProfile is null) return;
            var mode = value ? ProfileRoutingMode.Rule : ProfileRoutingMode.Global;
            if (SelectedRoutingMode == mode) return;
            SelectedRoutingMode = mode;
        }
    }
    public ProfileRoutingMode SelectedRoutingMode
    {
        get => SelectedProfile?.EffectiveRoutingMode ?? ProfileRoutingMode.Rule;
        set
        {
            if (SelectedProfile is null || SelectedProfile.EffectiveRoutingMode == value) return;
            if (!CanModify) { OnPropertyChanged(); return; }
            try
            {
                var edited = SelectedProfile.Clone();
                edited.RoutingMode = value;
                edited.BypassMainland = value == ProfileRoutingMode.Rule;
                if (!_repository.Update(edited)) { OnPropertyChanged(); return; }
                Reload(edited.Id);
                Log.Info(value switch
                {
                    ProfileRoutingMode.Rule => $"已为节点「{edited.Name}」设置分流模式：规则分流（自定义规则 + 绕过大陆，未命中走隧道）。",
                    ProfileRoutingMode.Global => $"已为节点「{edited.Name}」设置分流模式：全局代理（全部流量经隧道）。",
                    _ => $"已为节点「{edited.Name}」设置分流模式：全部直连（本地代理不进入隧道）。"
                });
            }
            catch (Exception ex)
            {
                Log.Error($"保存分流模式设置失败：{ex.Message}");
                ReportStorageFailure("无法保存分流模式设置", ex);
                OnPropertyChanged();
            }
        }
    }
    public string BypassMainlandSummary => SelectedRoutingMode switch
    {
        ProfileRoutingMode.Rule => _routingRules.Rules.Count > 0
            ? $"规则分流 · 自定义 {_routingRules.Rules.Count} 条 + 绕过大陆"
            : "规则分流 · 国内直连 / 其余走隧道",
        ProfileRoutingMode.Global => "全局代理 · 全部流量经隧道",
        _ => "全部直连 · 本地代理不进入隧道"
    };
    public string SelectedRoutingModeText => SelectedRoutingMode switch
    {
        ProfileRoutingMode.Rule => "规则分流",
        ProfileRoutingMode.Global => "全局代理",
        _ => "全部直连"
    };
    public RoutingRuleSet RoutingRules => _routingRules;
    public SmartProxyStats? RoutingStats => _engine.RoutingStats;
    public IReadOnlyDictionary<string, int> RuleHitCounts => _engine.RuleHitCounts;

    public bool SaveRoutingRules(string text, out IReadOnlyList<string> errors)
    {
        var parsed = RoutingRuleSet.Parse(text);
        errors = parsed.Errors;
        if (errors.Count > 0) return false;
        try
        {
            _routingRuleStore.Save(parsed.Rules);
            _routingRules = parsed.Rules;
            Log.Info($"已保存 {parsed.Rules.Rules.Count} 条自定义分流规则；{(IsEngineActive ? "当前连接仍使用启动时的规则快照，重新连接后生效。" : "下次连接生效。")}");
            OnPropertyChanged(nameof(RoutingRules));
            OnPropertyChanged(nameof(BypassMainlandSummary));
            OnPropertyChanged(string.Empty);
            Notice?.Invoke($"已保存 {parsed.Rules.Rules.Count} 条自定义分流规则。", false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportStorageFailure("保存自定义分流规则", ex);
            errors = [$"保存失败：{ex.Message}"];
            return false;
        }
    }

    public MainViewModel()
    {
        DataDirectory = ProfileStore.DefaultDirectory();
        Log = new AppLog(Path.Combine(DataDirectory, "logs"));
        Telemetry = new TelemetryViewModel();
        ThemeManager.ThemeChanged += OnThemeChanged;
        _appVersion = typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        AppVersionText = $"Tsubasa Desk {_appVersion}  ·  智能分流代理";
        Log.Info($"Tsubasa Desk {_appVersion} 启动；数据目录：{DataDirectory}");
        AppUpdates = new AppUpdateService(AppContext.BaseDirectory, DataDirectory,
            AppUpdateService.TryParseVersion(_appVersion, out var appVersionValue) ? appVersionValue : typeof(MainViewModel).Assembly.GetName().Version);
        NodeTests = new NodeTestService(DataDirectory, Path.Combine(AppContext.BaseDirectory, "engine", "yamabiko.exe"));
        _routingRuleStore = new RoutingRuleStore(DataDirectory);
        var loadedRules = _routingRuleStore.Load();
        _routingRules = loadedRules.Rules;
        if (loadedRules.Errors.Count > 0) Log.Warn($"自定义分流规则部分无效：{loadedRules.Errors[0]}");
        if (_routingRules.Rules.Count > 0) Log.Info($"已加载 {_routingRules.Rules.Count} 条自定义分流规则。");
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2.5));
                AppUpdateService.CleanupTransientFiles(DataDirectory);
            }
            catch { }
        });
        _systemProxy = SystemProxyManager.CreateForCurrentUser(DataDirectory, Log);
        if (_systemProxy.TryRecoverPending(out var recovered))
        {
            _systemProxyMessage = recovered;
        }
        _repairService = new ConnectionRepairService(DataDirectory, _systemProxy, Path.Combine(DataDirectory, "runtime"), Log);
        _repository = new ProfileRepository(new ProfileStore(DataDirectory, new DpapiProtector()));
        EngineUpdates = new EngineUpdateService(AppContext.BaseDirectory, DataDirectory);
        var binary = EngineUpdates.ResolveInstalledBinary();
        Log.Info($"连接核心：{binary}；已加载 {_repository.State.Profiles.Count} 个本机节点。");
        if (!File.Exists(binary)) Log.Error("找不到连接核心 engine\\yamabiko.exe，无法建立连接。");
        _engine = CreateEngineSession(binary);
        Reload(_repository.State.SelectedId);
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(260) };
        _timer.Tick += (_, _) =>
        {
            PollEngine();
            SampleTimeline();
            TickTelemetryClock();
        };
        _timer.Start();
        _reconnectTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(2) };
        _reconnectTimer.Tick += OnReconnectTimerTick;
        _healthTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = AutoReconnectPolicy.HealthCheckInterval };
        _healthTimer.Tick += OnHealthTimerTick;
        _healthTimer.Start();
    }

    public TunnelProfile? SelectedProfile
    {
        get => _selected;
        set
        {
            if (ReferenceEquals(_selected, value)) return;
            // A connected session always has a selected node. Keep it while its replacement is starting.
            if (value is null && _engine.IsActive)
            {
                OnPropertyChanged();
                return;
            }
            _selected = value;
            if (!_failoverSelection) _failedFailoverIds.Clear();
            if (!_suppressPersist && value is not null)
            {
                try { _repository.Select(value.Id); }
                catch (Exception ex) { ReportStorageFailure("无法记住当前节点", ex); }
            }
            OnPropertyChanged();
            OnPropertyChanged(string.Empty);
            UpdateTelemetry();
            // Selection is the single source of truth: while connected, choosing another node
            // moves the live session (and its system proxy) to that node without an extra click.
            if (!_disposeStarted && value is not null && _engine.IsActive && value.Id != _activeProfileId)
                QueueReconcile();
        }
    }

    private void QueueReconcile()
    {
        if (_disposeStarted || _reconciling) return;
        _reconciling = true;
        _reconcileTask = ReconcileConnectionAsync();
    }

    /// <summary>Rearms the active session for the latest selection. All engine start/stop calls are serialized.</summary>
    private async Task ReconcileConnectionAsync()
    {
        try
        {
            _reconnectTimer.Stop();
            _reconnectAgain = false;
            _reconnectAttempt = 0;
            while (true)
            {
                await _connectionGate.WaitAsync();
                try
                {
                    if (_disposeStarted || !_engine.IsActive) break;
                    var target = _selected;
                    if (target is null || target.Id == _activeProfileId) break;

                    _switching = true;
                    _healthFailures.Reset();
                    _healthySince = DateTimeOffset.MinValue;
                    _autoRetryExhausted = false;
                    var leaving = Profiles.FirstOrDefault(p => p.Id == _activeProfileId)?.Name ?? "当前节点";
                    var profile = target.Clone();
                    Log.Info($"正在切换节点：「{leaving}」→「{profile.Name}」；将重新建立加密通道并更新 Windows 系统代理。");
                    try
                    {
                        // StopAsync releases the local listener and lets PollEngine restore the original proxy first.
                        var stopping = _engine.StopAsync();
                        PollEngine();
                        await stopping;
                        _activeProfileId = null;
                        PollEngine();
                        if (_disposeStarted) break;

                        // Another click may have arrived while the old core was stopping. Only start the latest choice.
                        target = _selected;
                        if (target is null) break;
                        profile = target.Clone();
                        _activeProfileId = profile.Id;
                        _lastTrafficLog = default;
                        Log.Info($"切换连接：启动节点「{profile.Name}」→ {profile.Endpoint}；自动接管 Windows 系统代理：{(profile.AutoSystemProxy ? "是" : "否")}；分流模式：{RoutingModeLabel(profile.EffectiveRoutingMode)}。");
                        var starting = _engine.StartAsync(profile, _routingRules, _connectionMode);
                        PollEngine();
                        await starting;
                        PollEngine();
                        // If the user chose yet another node during startup, consume it in the next iteration.
                        if (_selected?.Id == profile.Id) break;
                    }
                    catch (Exception ex)
                    {
                        _userWantsConnected = false;
                        _reconnectTimer.Stop();
                        _reconnectAttempt = 0;
                        _autoRetryExhausted = false;
                        _reconnectAgain = false;
                        PollEngine();
                        Log.Error($"无法切换到节点「{profile.Name}」：{ex.Message}");
                        Notice?.Invoke(string.IsNullOrWhiteSpace(ex.Message) ? $"无法切换到节点「{profile.Name}」。" : ex.Message, true);
                        break;
                    }
                }
                finally { _connectionGate.Release(); }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"切换节点时发生意外错误：{ex.Message}");
        }
        finally
        {
            _switching = false;
            _reconciling = false;
            PollEngine();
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
        var previous = _snapshot;
        var next = _engine.Snapshot();
        if (next.Phase == _snapshot.Phase && next.Secured == _snapshot.Secured && next.BytesUp == _snapshot.BytesUp &&
            next.BytesDown == _snapshot.BytesDown && next.RttMs == _snapshot.RttMs && next.LossPercent == _snapshot.LossPercent &&
            next.Error == _snapshot.Error && next.Problem == _snapshot.Problem && next.ProxyAddress == _snapshot.ProxyAddress &&
            next.SmartRouting == _snapshot.SmartRouting && next.ConnectionMode == _snapshot.ConnectionMode &&
            SameTelemetry(next.Telemetry, _snapshot.Telemetry)) return;
        var now = DateTimeOffset.UtcNow;
        var stateChanged = next.Phase != previous.Phase || next.Secured != previous.Secured;
        _snapshot = next;
        if (stateChanged)
        {
            _snapshotSince = now;
            if (next.Phase == EnginePhase.Running && next.Secured)
            {
                if (!(previous.Phase == EnginePhase.Running && previous.Secured))
                {
                    _healthySince = now;
                    _healthFailures.Reset();
                    Timeline.AddEvent(now, "连接成功", $"节点「{SelectedProfile?.Name ?? "当前节点"}」加密隧道已连通");
                }
            }
            else
            {
                _healthySince = DateTimeOffset.MinValue;
                if (next.Phase == EnginePhase.Faulted && previous.Phase != EnginePhase.Faulted)
                    Timeline.AddEvent(now, "异常", "连接核心异常退出或握手失败");
            }
        }
        LogStateTransition(previous, next);
        UpdateSystemProxy(next);
        if (stateChanged && next.Phase == EnginePhase.Faulted && !_switching &&
            _autoReconnectEnabled && _userWantsConnected && !_disposeStarted && !_autoRetryExhausted)
        {
            Log.Warn("连接核心异常退出，准备自动重连。");
            ScheduleNextRetry("连接核心异常退出");
        }
        UpdateTelemetry();
        OnPropertyChanged(string.Empty);
    }

    private void SampleTimeline()
    {
        if (_snapshot.Phase != EnginePhase.Running || !_snapshot.Secured) return;
        var now = DateTimeOffset.UtcNow;
        if (_lastHistorySampleAt != DateTimeOffset.MinValue && now - _lastHistorySampleAt < TimeSpan.FromSeconds(2)) return;
        _lastHistorySampleAt = now;
        Timeline.AddSample(new ConnectionSample(now, _snapshot.RttMs, _snapshot.LossPercent, _snapshot.BytesUp, _snapshot.BytesDown));
        UpdateTelemetry();
    }

    private static bool SameTelemetry(EngineTelemetry? left, EngineTelemetry? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return false;
        return left.RttMs == right.RttMs && left.MinRttMs == right.MinRttMs &&
               left.LossPercent == right.LossPercent && left.BtlBwMbps == right.BtlBwMbps &&
               left.MaxWire == right.MaxWire && left.WindowLo == right.WindowLo && left.WindowHi == right.WindowHi &&
               left.Delivered == right.Delivered && left.Recovered == right.Recovered &&
               left.BytesUp == right.BytesUp && left.BytesDown == right.BytesDown &&
               left.Secured == right.Secured && left.Score == right.Score &&
               left.Paths.SequenceEqual(right.Paths);
    }

    private void UpdateTelemetry()
    {
        var connectedSince = _snapshot.Phase == EnginePhase.Running && _snapshot.Secured && _healthySince != DateTimeOffset.MinValue
            ? _healthySince
            : (DateTimeOffset?)null;
        Telemetry.Update(_snapshot, SelectedProfile, Timeline.GetSamples(), connectedSince, DateTimeOffset.UtcNow);
    }

    private void TickTelemetryClock()
    {
        if (SelectedProfile is null) return;
        var now = DateTimeOffset.UtcNow;
        if (_lastTelemetryClockTick != DateTimeOffset.MinValue && now - _lastTelemetryClockTick < TimeSpan.FromSeconds(1)) return;
        _lastTelemetryClockTick = now;
        UpdateTelemetry();
    }

    private void LogStateTransition(EngineSnapshot previous, EngineSnapshot next)
    {
        if (previous.Phase != next.Phase)
        {
            switch (next.Phase)
            {
                case EnginePhase.Starting:
                    Log.Info("正在启动连接核心并生成本次会话配置…");
                    break;
                case EnginePhase.Running:
                    Log.Info(next.ConnectionMode == EngineConnectionMode.Tun
                        ? $"连接核心 v{next.ControlVersion} 已就绪（TUN 管理员核心）；{(next.Secured ? "TUN 全流量已接管。" : "正在等待远端握手。")}"
                        : string.IsNullOrEmpty(next.ControlVersion)
                        ? "连接核心已响应控制接口，正在等待安全会话。"
                        : $"连接核心 v{next.ControlVersion} 已就绪，本地代理监听 {next.ProxyAddress}；{(next.Secured ? "加密隧道已连通。" : "正在与远端节点握手。")}");
                    break;
                case EnginePhase.Stopping:
                    Log.Info("正在停止连接核心并关闭本地代理…");
                    break;
                case EnginePhase.Faulted:
                    Log.Error(string.IsNullOrWhiteSpace(next.Error) ? "连接失败：连接核心已停止。" : next.Error);
                    break;
                case EnginePhase.Idle:
                    Log.Info("连接已停止，连接核心已退出。");
                    break;
            }
        }
        else if (!previous.Secured && next.Secured)
        {
            Log.Info($"加密隧道已连通：RTT {next.RttMs:0.0} ms，丢包 {next.LossPercent:0.0}%。");
        }
        else if (previous.Secured && !next.Secured && next.Phase == EnginePhase.Running)
        {
            Log.Warn("远端安全会话暂时中断，正在等待重新握手。");
        }
        if (next.Phase == EnginePhase.Running && next.Secured)
        {
            var now = DateTimeOffset.UtcNow;
            if (_lastTrafficLog == default || now - _lastTrafficLog >= TimeSpan.FromSeconds(15))
            {
                _lastTrafficLog = now;
                Log.Info($"链路状态：RTT {next.RttMs:0.0} ms，丢包 {next.LossPercent:0.0}%，已接收 {next.BytesDown} 字节，已发送 {next.BytesUp} 字节。");
            }
        }
    }

    private void UpdateSystemProxy(EngineSnapshot next)
    {
        var wasManaged = _systemProxy.IsManaged;
        var hadPendingRollback = _systemProxy.HasPendingRollback;
        // TUN owns routes, not WinINET. Never enable, or keep enabled, the
        // local proxy for a connection that uses the adapter.
        if (_connectionMode == EngineConnectionMode.Tun || next.ConnectionMode == EngineConnectionMode.Tun)
        {
            _proxyAttempted = true;
            if (wasManaged || hadPendingRollback)
            {
                _systemProxy.TryDisable(out var restored);
                _systemProxyMessage = restored;
            }
            else _systemProxyMessage = "TUN 全流量未使用 Windows 系统代理。";
            return;
        }
        if (next.Phase != EnginePhase.Running || !next.Secured)
        {
            _proxyAttempted = false;
            if (wasManaged || hadPendingRollback)
            {
                var restored = _systemProxy.TryDisable(out var message);
                _systemProxyMessage = message;
                if (!restored && (_systemProxy.IsManaged || _systemProxy.HasPendingRollback))
                    Notice?.Invoke(message, true);
            }
            return;
        }
        if (_proxyAttempted) return;
        _proxyAttempted = true;
        if (SelectedProfile?.AutoSystemProxy != true)
        {
            _systemProxyMessage = "此节点已关闭自动系统代理，未修改 Windows 设置。";
            Log.Info(_systemProxyMessage);
            return;
        }
        var enabled = _systemProxy.TryEnable(next.ProxyAddress, out var result);
        _systemProxyMessage = result;
        if (!enabled)
        {
            Notice?.Invoke(result, true);
        }
        else if (!wasManaged)
        {
            Notice?.Invoke("已连接，Windows 系统代理已接管。", false);
        }
    }

    private string? ElevatedConnectionPreflight(TunnelProfile profile)
    {
        if (_connectionMode != EngineConnectionMode.Tun) return null;
        if (profile.EffectiveRoutingMode == ProfileRoutingMode.Direct)
            return "TUN 全流量不支持「全部直连」节点模式，请把节点分流改为规则或全局，或切回系统代理连接方式。";
        if (_systemProxy.IsManaged || _systemProxy.HasPendingRollback)
            return "TUN 模式要求系统代理处于未接管状态。请先断开当前连接或恢复上一次系统代理。";
        if (_systemProxy.TryDescribeActiveProxy(out var proxy))
            return $"TUN 模式需要先关闭其他系统代理（检测到 {proxy}）；未修改该代理。可切换到系统代理模式，或关闭它后再连接。";
        var adapters = NetworkConflictDetector.ActiveVpnAdapters();
        if (adapters.Count > 0)
            return $"检测到可能冲突的 VPN/虚拟网卡：{adapters[0]}。请先断开它（未自动修改），避免同时接管默认路由。";
        return null;
    }

    public async Task ToggleConnectionAsync()
    {
        await _connectionGate.WaitAsync();
        try
        {
            if (_disposeStarted) return;
            if (_engine.IsActive)
            {
                _userWantsConnected = false;
                _failedFailoverIds.Clear();
                _reconnectTimer.Stop();
                _reconnectAttempt = 0;
                _autoRetryExhausted = false;
                _reconnectAgain = false;
                _healthFailures.Reset();
                Log.Info("已请求断开连接。");
                Timeline.AddEvent(DateTimeOffset.UtcNow, "手动断开", "用户请求断开连接");
                try { await _engine.StopAsync(); }
                finally
                {
                    _activeProfileId = null;
                    PollEngine();
                }
                var proxyNeedsAttention = _systemProxy.IsManaged || _systemProxy.HasPendingRollback;
                var tunConnection = _connectionMode == EngineConnectionMode.Tun || _snapshot.ConnectionMode == EngineConnectionMode.Tun;
                Notice?.Invoke(tunConnection
                    ? (proxyNeedsAttention ? "TUN 连接已断开，但系统代理恢复失败，请查看运行日志。" : "TUN 连接已断开，核心与路由已交给正常停止流程清理。")
                    : (proxyNeedsAttention ? "连接已断开；但系统代理恢复失败，请查看运行日志。" : "连接已断开，本地端口已关闭，Windows 系统代理已恢复。"), proxyNeedsAttention);
                return;
            }
            if (SelectedProfile is null) return;
            var preflight = ElevatedConnectionPreflight(SelectedProfile);
            if (preflight is not null)
            {
                Log.Warn(preflight);
                Notice?.Invoke(preflight, true);
                return;
            }
            _userWantsConnected = true;
            _failedFailoverIds.Clear();
            _reconnectAttempt = 0;
            _autoRetryExhausted = false;
            _reconnectAgain = false;
            _healthFailures.Reset();
            _reconnectTimer.Stop();
            Timeline.AddEvent(DateTimeOffset.UtcNow, "手动连接", $"请求连接「{SelectedProfile.Name}」");
            var profile = SelectedProfile.Clone();
            _activeProfileId = profile.Id;
            _lastTrafficLog = default;
            Log.Info($"请求连接节点「{profile.Name}」→ {profile.Endpoint}；自动接管 Windows 系统代理：{(profile.AutoSystemProxy ? "是" : "否")}；分流模式：{RoutingModeLabel(profile.EffectiveRoutingMode)}。");
            try
            {
                var starting = _engine.StartAsync(profile, _routingRules, _connectionMode);
                PollEngine();
                await starting;
                PollEngine();
            }
            catch (Exception ex)
            {
                _activeProfileId = null;
                _userWantsConnected = false;
                _failedFailoverIds.Clear();
                _reconnectTimer.Stop();
                PollEngine();
                Log.Error($"无法启动连接：{ex.Message}");
                Notice?.Invoke(string.IsNullOrWhiteSpace(ex.Message) ? "无法启动连接。" : ex.Message, true);
            }
        }
        finally { _connectionGate.Release(); }
    }

    public string BackupNodeSummary
    {
        get
        {
            if (_selected is null) return "自动切换：未设置";
            var backup = _repository.ResolveBackup(_selected.Id);
            return backup is null ? "自动切换：未设置" : $"自动切换：{backup.Name}";
        }
    }

    public string? SelectedBackupId => _selected is null ? null : _repository.GetBackupId(_selected.Id);

    public bool SetSelectedBackup(string? backupId)
    {
        if (_selected is null) return false;
        try
        {
            var clean = string.IsNullOrWhiteSpace(backupId) ? null : backupId;
            if (clean is not null && clean == _selected.Id) return false;
            var backupName = clean is null ? null : Profiles.FirstOrDefault(p => p.Id == clean)?.Name;
            if (clean is not null && backupName is null) return false;
            if (!_repository.SetBackup(_selected.Id, clean)) return false;
            _failedFailoverIds.Clear();
            if (clean is null) Log.Info($"已关闭节点「{_selected.Name}」的自动故障切换。");
            else Log.Info($"已为节点「{_selected.Name}」设置备用节点「{backupName}」；连续自动重连失败后切换。");
            OnPropertyChanged(nameof(BackupNodeSummary));
            OnPropertyChanged(string.Empty);
            Notice?.Invoke(clean is null ? "已关闭自动切换备用节点。" : $"已设置备用节点「{backupName}」。", false);
            return true;
        }
        catch (Exception ex)
        {
            ReportStorageFailure("保存备用节点设置", ex);
            return false;
        }
    }

    public IReadOnlyList<NodeSubscription> Subscriptions => _repository.Subscriptions;

    public ProfileBatchImportResult ImportBatchText(string text)
    {
        var parsed = SubscriptionParser.Parse(text);
        var result = _repository.ImportMany(parsed.Profiles);
        Reload(_repository.State.SelectedId);
        var warning = parsed.Warnings.Count > 0 ? $"，跳过 {parsed.Warnings.Count} 条无法识别的链接" : "";
        Log.Info($"批量导入完成：新增 {result.Added} 个节点，更新 {result.Updated} 个{warning}。");
        return result;
    }

    public async Task<SubscriptionSyncResult> AddSubscriptionAsync(string name, string url,
        CancellationToken cancellationToken = default)
    {
        var parsed = await _subscriptionClient.FetchAsync(url, cancellationToken);
        var actualName = string.IsNullOrWhiteSpace(name) ? new Uri(url.Trim()).Host : name.Trim();
        var result = _repository.SyncSubscription(null, actualName, url.Trim(), parsed.Profiles, DateTimeOffset.Now);
        Reload(_repository.State.SelectedId);
        Log.Info($"订阅「{actualName}」导入完成：新增 {result.Added} 个节点，更新 {result.Updated} 个，移除 {result.Removed} 个。");
        return result;
    }

    public async Task<SubscriptionSyncResult> RefreshSubscriptionAsync(NodeSubscription subscription,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        var parsed = await _subscriptionClient.FetchAsync(subscription.Url, cancellationToken);
        var result = _repository.SyncSubscription(subscription.Id, subscription.Name, subscription.Url,
            parsed.Profiles, DateTimeOffset.Now);
        Reload(_repository.State.SelectedId);
        Log.Info($"订阅「{subscription.Name}」刷新完成：新增 {result.Added} 个节点，更新 {result.Updated} 个，移除 {result.Removed} 个。");
        return result;
    }

    public bool RemoveSubscription(string subscriptionId, out string removedName)
    {
        var record = _repository.Subscriptions.FirstOrDefault(s => s.Id == subscriptionId);
        removedName = record?.Name ?? "";
        if (record is null || !_repository.RemoveSubscription(subscriptionId, removeProfiles: true)) return false;
        Reload(_repository.State.SelectedId);
        Log.Info($"订阅「{removedName}」已移除，其导入的节点也已从本机删除。");
        return true;
    }

    public bool AutoReconnectEnabled => _autoReconnectEnabled;
    public int AutoReconnectAttempt => _reconnectAttempt;

    /// <summary>Called when the settings switch changes. Manual disconnects are never retried.</summary>
    public void SetAutoReconnectEnabled(bool enabled)
    {
        if (_autoReconnectEnabled == enabled) return;
        _autoReconnectEnabled = enabled;
        if (!enabled)
        {
            _reconnectTimer.Stop();
            _reconnectAttempt = 0;
            _healthFailures.Reset();
            _autoRetryExhausted = false;
            _reconnectAgain = false;
            Log.Info("已关闭断线自动重连。");
            return;
        }
        Log.Info("已开启断线自动重连。");
        if (!_disposeStarted && _userWantsConnected && _snapshot.Phase is EnginePhase.Faulted or EnginePhase.Idle)
        {
            _reconnectAttempt = 0;
            _autoRetryExhausted = false;
            RequestAutoReconnect("恢复自动重连", TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Invoked by the window after network adapters change or the system resumes from sleep.
    /// Manual disconnects and disabled settings are respected; a fresh network gets a fresh retry budget.
    /// </summary>
    public void OnNetworkEnvironmentChanged(string reason)
    {
        if (_disposeStarted || !_autoReconnectEnabled || !_userWantsConnected) return;
        if (_snapshot.Phase == EnginePhase.Stopping) return;
        _autoRetryExhausted = false;
        _failedFailoverIds.Clear();
        _reconnectAttempt = 0;
        _healthFailures.Reset();
        _healthySince = DateTimeOffset.MinValue;
        Log.Info($"{reason}：准备自动重连当前节点。");
        Timeline.AddEvent(DateTimeOffset.UtcNow, "网络变化", reason);
        RequestAutoReconnect(reason, TimeSpan.Zero);
    }

    private void RequestAutoReconnect(string reason, TimeSpan delay)
    {
        if (_disposeStarted || !_autoReconnectEnabled || !_userWantsConnected) return;
        _reconnectReason = reason;
        if (_reconnectInProgress)
        {
            _reconnectAgain = true;
            return;
        }
        _reconnectTimer.Stop();
        _reconnectTimer.Interval = delay <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : delay;
        _reconnectTimer.Start();
    }

    private void ScheduleNextRetry(string reason)
    {
        if (_disposeStarted || !_autoReconnectEnabled || !_userWantsConnected || _autoRetryExhausted) return;
        if (!AutoReconnectPolicy.CanRetry(_reconnectAttempt))
        {
            ExhaustAutoReconnect();
            return;
        }
        var delay = AutoReconnectPolicy.DelayBeforeNextAttempt(_reconnectAttempt);
        _reconnectReason = reason;
        _reconnectTimer.Stop();
        _reconnectTimer.Interval = delay;
        _reconnectTimer.Start();
        Log.Warn($"将在 {delay.TotalSeconds:0} 秒后自动重连当前节点（第 {_reconnectAttempt + 1}/{AutoReconnectPolicy.MaxAttempts} 次）。");
    }

    private void ExhaustAutoReconnect()
    {
        if (_autoRetryExhausted) return;
        if (TryFailoverToBackup()) return;
        _autoRetryExhausted = true;
        _reconnectTimer.Stop();
        Log.Error($"自动重连本轮已尝试 {_reconnectAttempt} 次仍失败，暂停重试；网络恢复或手动重新连接时会再次尝试。");
        Notice?.Invoke("自动重连暂未成功，已暂停重试；请检查网络或节点后手动重新连接。", true);
    }

    private bool TryFailoverToBackup()
    {
        if (_selected is null) return false;
        _failedFailoverIds.Add(_selected.Id);
        var backup = _repository.ResolveBackup(_selected.Id, _failedFailoverIds);
        if (backup is null) return false;
        var failedName = _selected.Name;
        var target = Profiles.FirstOrDefault(p => p.Id == backup.Id);
        if (target is null) return false;
        try
        {
            _failoverSelection = true;
            SelectedProfile = target;
        }
        finally { _failoverSelection = false; }
        if (SelectedProfile?.Id != backup.Id) return false;
        _reconnectTimer.Stop();
        _autoRetryExhausted = false;
        _reconnectAttempt = 0;
        _reconnectAgain = false;
        _healthFailures.Reset();
        _healthySince = DateTimeOffset.MinValue;
        Log.Warn($"节点「{failedName}」自动重连失败，切换到备用节点「{backup.Name}」继续自动重连。");
        Timeline.AddEvent(DateTimeOffset.UtcNow, "故障切换", $"「{failedName}」→ 备用节点「{backup.Name}」");
        Notice?.Invoke($"「{failedName}」暂时无法连接，已自动切换到备用节点「{backup.Name}」。", false);
        RequestAutoReconnect("自动切换到备用节点", TimeSpan.Zero);
        return true;
    }

    private async void OnReconnectTimerTick(object? sender, EventArgs e)
    {
        _reconnectTimer.Stop();
        if (_disposeStarted || !_autoReconnectEnabled || !_userWantsConnected) return;
        if (_reconnectInProgress)
        {
            _reconnectAgain = true;
            return;
        }
        await RunAutoReconnectAttemptAsync(_reconnectReason);
    }

    private async Task RunAutoReconnectAttemptAsync(string reason)
    {
        _reconnectInProgress = true;
        try
        {
            if (!AutoReconnectPolicy.CanRetry(_reconnectAttempt))
            {
                ExhaustAutoReconnect();
                return;
            }
            await _connectionGate.WaitAsync();
            try
            {
                if (_disposeStarted || !_autoReconnectEnabled || !_userWantsConnected) return;
                if (_switching) return;
                _reconnectAttempt++;
                _reconnectReason = reason;
                _healthySince = DateTimeOffset.MinValue;
                _healthFailures.Reset();
                Log.Info($"开始第 {_reconnectAttempt}/{AutoReconnectPolicy.MaxAttempts} 次自动重连：{reason}。");
                Timeline.AddEvent(DateTimeOffset.UtcNow, "自动重连", $"第 {_reconnectAttempt}/{AutoReconnectPolicy.MaxAttempts} 次：{reason}");
                var stopping = _engine.StopAsync();
                PollEngine();
                await stopping;
                _activeProfileId = null;
                PollEngine();
                if (_disposeStarted || !_autoReconnectEnabled || !_userWantsConnected) return;
                var target = _selected;
                if (target is null)
                {
                    ScheduleNextRetry("没有可用节点");
                    return;
                }
                var profile = target.Clone();
                _activeProfileId = profile.Id;
                _lastTrafficLog = default;
                Log.Info($"自动重连：启动节点「{profile.Name}」→ {profile.Endpoint}；自动接管 Windows 系统代理：{(profile.AutoSystemProxy ? "是" : "否")}。");
                try
                {
                    var starting = _engine.StartAsync(profile, _routingRules, _connectionMode);
                    PollEngine();
                    await starting;
                    PollEngine();
                }
                catch (Exception ex)
                {
                    Log.Error($"自动重连第 {_reconnectAttempt} 次失败：{ex.Message}");
                    PollEngine();
                    if (_snapshot.Phase != EnginePhase.Faulted) ScheduleNextRetry("连接启动失败");
                }
            }
            finally { _connectionGate.Release(); }
        }
        catch (Exception ex)
        {
            Log.Error($"自动重连过程中发生错误：{ex.Message}");
            PollEngine();
            ScheduleNextRetry("自动重连异常");
        }
        finally
        {
            _reconnectInProgress = false;
            if (_reconnectAgain && !_disposeStarted)
            {
                _reconnectAgain = false;
                RequestAutoReconnect(_reconnectReason, TimeSpan.Zero);
            }
        }
    }

    private async void OnHealthTimerTick(object? sender, EventArgs e)
    {
        if (_disposeStarted || _healthProbeRunning || !_autoReconnectEnabled || !_userWantsConnected) return;
        var now = DateTimeOffset.UtcNow;
        var snap = _snapshot;
        if ((snap.Phase is EnginePhase.Starting or EnginePhase.Running) &&
            !(snap.Phase == EnginePhase.Running && snap.Secured))
        {
            if (now - _snapshotSince >= AutoReconnectPolicy.HandshakeTimeout && !_reconnectInProgress)
            {
                Log.Warn(snap.Phase == EnginePhase.Running ? "等待安全会话握手超时，将自动重连。" : "连接核心启动超时，将自动重连。");
                _healthFailures.Reset();
                RequestAutoReconnect(snap.Phase == EnginePhase.Running ? "握手超时" : "核心启动超时", TimeSpan.Zero);
            }
            return;
        }
        if (snap.Phase != EnginePhase.Running || !snap.Secured) return;

        if (_healthySince != DateTimeOffset.MinValue && now - _healthySince >= AutoReconnectPolicy.HealthyResetDelay)
        {
            if (_reconnectAttempt > 0)
            {
                _reconnectAttempt = 0;
                Log.Info("隧道已稳定运行 30 秒，自动重连计数已重置。");
            }
            _autoRetryExhausted = false;
            _failedFailoverIds.Clear();
        }

        _healthProbeRunning = true;
        var probeProxy = snap.ProxyAddress;
        var probeStartedAt = snap.StartedAt;
        bool healthy;
        try { healthy = snap.ConnectionMode == EngineConnectionMode.Tun
            ? await _healthProbe.CheckDirectAsync()
            : await _healthProbe.CheckAsync(snap.ProxyAddress); }
        catch (OperationCanceledException) { return; }
        catch { healthy = false; }
        finally { _healthProbeRunning = false; }

        if (_disposeStarted || !_autoReconnectEnabled || !_userWantsConnected) return;
        if (_snapshot.Phase != EnginePhase.Running || !_snapshot.Secured) return;
        if (_snapshot.ProxyAddress != probeProxy || _snapshot.StartedAt != probeStartedAt) return;
        if (healthy)
        {
            _healthFailures.RecordSuccess();
            return;
        }
        if (_healthFailures.RecordFailure())
        {
            Log.Warn($"健康检查连续 {AutoReconnectPolicy.HealthFailureThreshold} 次失败：隧道可能已失效，将自动重连。");
            Timeline.AddEvent(DateTimeOffset.UtcNow, "健康检查", $"连续 {AutoReconnectPolicy.HealthFailureThreshold} 次失败，触发自动重连");
            RequestAutoReconnect("隧道健康检查失败", TimeSpan.Zero);
        }
        else
        {
            Log.Warn($"健康检查失败（{_healthFailures.ConsecutiveFailures}/{AutoReconnectPolicy.HealthFailureThreshold}），继续观察。");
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
    public bool IsFaulted => _snapshot.Phase == EnginePhase.Faulted;
    public string NodeCountText => Profiles.Count == 1 ? "1 个节点" : $"{Profiles.Count} 个节点";
    public string NodeCountShortText => Profiles.Count == 1 ? "1 条" : $"{Profiles.Count} 条";
    public string DetailSummary
    {
        get
        {
            if (SelectedProfile is not { } profile) return "";
            var summary = profile.ServerCountText;
            if (profile.ServerPorts > 0) summary += $" · 端口组 {profile.ServerPorts}";
            summary += string.IsNullOrWhiteSpace(profile.ServerCore) ? " · 服务端核心未知" : $" · 服务端 {profile.ServerCore}";
            return summary + " · 本地代理";
        }
    }
    public string CoreCompatibilityNoticeText => SelectedProfile is { } profile
        ? EngineCompatibility.ServerCoreNotice(profile.ServerCore, _snapshot.ControlVersion) ?? ""
        : "";
    public Visibility CoreCompatibilityNoticeVisibility =>
        string.IsNullOrEmpty(CoreCompatibilityNoticeText) ? Visibility.Collapsed : Visibility.Visible;
    public bool IsActive => _snapshot.Phase is EnginePhase.Starting or EnginePhase.Running or EnginePhase.Stopping;
    public string ConnectLabel => _snapshot.Phase == EnginePhase.Stopping ? (_switching ? "正在切换…" : "正在断开…") : _snapshot.Phase == EnginePhase.Starting ? "取消连接" : "断开连接";
    public string IdleConnectLabel => _snapshot.Phase == EnginePhase.Starting ? (_switching ? "正在切换…" : "正在连接…") : "连接节点";
    public bool CanPressConnect => CanConnect && _snapshot.Phase != EnginePhase.Starting;
    public string PowerActionLabel => IsActive && _snapshot.Phase != EnginePhase.Faulted ? ConnectLabel : IdleConnectLabel;
    public string ConnectionStateLabel => _snapshot.Phase == EnginePhase.Running && _snapshot.Secured ? "已连接" : StatusLabel;

    public string StatusLabel => _switching && _snapshot.Phase is EnginePhase.Starting or EnginePhase.Stopping ? "正在切换" : _snapshot.Phase switch
    {
        EnginePhase.Starting => "正在连接",
        EnginePhase.Running when _snapshot.Secured => "已保护",
        EnginePhase.Running => "握手中",
        EnginePhase.Stopping => "正在断开",
        EnginePhase.Faulted => "连接异常",
        _ => "未连接"
    };

    public string HeroStatus => _switching && _snapshot.Phase == EnginePhase.Starting ? "正在建立新的安全通道" : _switching && _snapshot.Phase == EnginePhase.Stopping ? "正在切换节点" : _snapshot.Phase switch
    {
        EnginePhase.Starting => "正在建立安全通道",
        EnginePhase.Running when _snapshot.Secured => "加密隧道已连通",
        EnginePhase.Running => "正在与远端握手",
        EnginePhase.Stopping => "正在关闭连接",
        EnginePhase.Faulted => "连接核心未就绪",
        _ => "静候起飞"
    };

    public string HeroTitle => _switching && _snapshot.Phase is EnginePhase.Starting or EnginePhase.Stopping ? "正在切换节点…" : _snapshot.Phase switch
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
            if (_switching && _snapshot.Phase is EnginePhase.Starting or EnginePhase.Stopping)
                return _snapshot.Phase == EnginePhase.Stopping
                    ? $"正在安全切换至 {name}，旧的本地代理正在关闭。"
                    : _connectionMode == EngineConnectionMode.Tun
                        ? $"正在通过管理员核心切换至 {name}；TUN 网卡由核心保持并等待新隧道就绪。"
                        : $"正在通过 {name} 建立新的加密通道，就绪后将自动更新 Windows 系统代理。";
            if (_connectionMode == EngineConnectionMode.Tun || _snapshot.ConnectionMode == EngineConnectionMode.Tun)
                return _snapshot.Phase switch
                {
                    EnginePhase.Starting => "正在请求管理员授权并准备 TUN 核心；首次连接可能显示 UAC。",
                    EnginePhase.Running when _snapshot.Secured => $"全部流量正通过 {name} 加密传输；TUN 已接管路由，未使用 Windows 系统代理。",
                    EnginePhase.Running => "管理员核心已启动，正在等待远端节点确认安全会话。",
                    EnginePhase.Stopping => "正在通过核心正常退出清理 TUN 网卡与路由。",
                    EnginePhase.Faulted => string.IsNullOrWhiteSpace(_snapshot.Error) ? "TUN 或管理员核心未能启动，请查看提示。" : _snapshot.Error,
                    _ => "已选择 TUN 全流量；连接时会请求管理员授权并接管路由与 DNS。"
                };
            return _snapshot.Phase switch
            {
                EnginePhase.Starting => $"正在通过 {name} 协商加密通道，请稍候。",
                EnginePhase.Running when _snapshot.Secured => _systemProxy.IsManaged
                    ? $"代理流量正通过 {name} 加密传输，Windows 系统代理已接管。"
                    : SelectedProfile?.AutoSystemProxy == false
                        ? $"代理流量正通过 {name} 加密传输，本地代理端口已就绪。"
                        : _proxyAttempted && !string.IsNullOrWhiteSpace(_systemProxyMessage)
                            ? $"加密通道已通过 {name} 连通，但 Windows 系统代理未接管；本地代理仍可使用。"
                            : $"加密通道已通过 {name} 连通，正在准备接管 Windows 系统代理。",
                EnginePhase.Running => "连接核心已启动，正在等待远端节点确认安全会话。",
                EnginePhase.Stopping => "正在关闭本地代理并停止连接核心。",
                EnginePhase.Faulted => string.IsNullOrWhiteSpace(_snapshot.Error) ? "请检查节点配置后重试，或查看下方提示。" : _snapshot.Error,
                _ => "点击「连接节点」，流量将沿着加密通道轻盈抵达。"
            };
        }
    }

    public Brush StatusBrush => ThemeManager.Brush(_snapshot.Phase switch
    {
        EnginePhase.Running when _snapshot.Secured => "StatusSecuredBrush",
        EnginePhase.Running => "StatusWarningBrush",
        EnginePhase.Starting => "StatusStartingBrush",
        EnginePhase.Faulted => "StatusErrorBrush",
        EnginePhase.Stopping => "StatusWarningBrush",
        _ => "StatusIdleBrush"
    }, _snapshot.Phase switch
    {
        EnginePhase.Running when _snapshot.Secured => "#45E0C0",
        EnginePhase.Running => "#F7B955",
        EnginePhase.Starting => "#5B9DFF",
        EnginePhase.Faulted => "#FB7185",
        EnginePhase.Stopping => "#F7B955",
        _ => "#7C8FA9"
    });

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
    public string ProxyChannelLabel => _connectionMode == EngineConnectionMode.Tun || _snapshot.ConnectionMode == EngineConnectionMode.Tun
        ? "连接方式" : "本地代理";
    public string ProxyText => _connectionMode == EngineConnectionMode.Tun || _snapshot.ConnectionMode == EngineConnectionMode.Tun
        ? (_snapshot.Phase == EnginePhase.Running && _snapshot.Secured ? "TUN 全流量" : _snapshot.Phase switch
        {
            EnginePhase.Starting => "正在启动 TUN…",
            EnginePhase.Running => "等待隧道就绪…",
            EnginePhase.Stopping => "正在清理 TUN…",
            EnginePhase.Faulted => "TUN 不可用",
            _ => "已选择 · 待连接"
        })
        : _snapshot.Phase == EnginePhase.Running && _snapshot.Secured
        ? _snapshot.ProxyAddress
        : _snapshot.Phase == EnginePhase.Running ? "等待隧道就绪…"
        : _snapshot.Phase == EnginePhase.Starting ? (_switching ? "正在切换节点…" : "正在启动核心…")
        : _switching && _snapshot.Phase == EnginePhase.Stopping ? "正在切换节点…"
        : _snapshot.Phase == EnginePhase.Faulted ? "代理不可用"
        : "连接后可用";
    public bool SystemProxyManaged => _systemProxy.IsManaged;
    public string SystemProxyRuleText => _connectionMode == EngineConnectionMode.Tun || _snapshot.ConnectionMode == EngineConnectionMode.Tun
        ? "未使用"
        : _switching && _snapshot.Phase is EnginePhase.Starting or EnginePhase.Stopping ? "切换中" : _systemProxy.IsManaged ? "已接管" : SelectedProfile?.AutoSystemProxy == false ? "已关闭" : "未接管";
    public Brush SystemProxyRuleBrush => ThemeManager.Brush(_systemProxy.IsManaged ? "RuleActiveBrush" : "RuleInactiveBrush", _systemProxy.IsManaged ? "#45E0C0" : "#8CA5C3");
    public string ProxyHint
    {
        get
        {
            if (_switching && _snapshot.Phase is EnginePhase.Starting or EnginePhase.Stopping)
            {
                var name = SelectedProfile?.Name ?? "新节点";
                return $"正在切换至「{name}」：正在重新建立本地代理通道，隧道就绪后将自动更新 Windows 系统代理设置。";
            }
            if (_connectionMode == EngineConnectionMode.Tun || _snapshot.ConnectionMode == EngineConnectionMode.Tun)
            {
                var tunStatus = _snapshot.Phase == EnginePhase.Running && _snapshot.Secured
                    ? "TUN 全流量已接管：IPv4 经核心路由，DNS 交给核心；不使用系统代理。"
                    : _snapshot.Phase == EnginePhase.Faulted
                        ? "TUN 启动失败；请查看提示。正常断开不会保留 TUN 接管。"
                        : _snapshot.Phase == EnginePhase.Running
                            ? "核心已启动，正在等待远端握手；TUN 就绪后才按安全连接展示。"
                            : "TUN 连接需要管理员权限；首次连接会显示 UAC，断开后核心会清理网卡与路由。";
                var tunRouting = _snapshot.Phase == EnginePhase.Running && _snapshot.Secured
                    ? SelectedRoutingMode switch
                    {
                        ProfileRoutingMode.Rule => "规则分流：官方核心按最具体规则及国内网络表分流，结果可能与系统代理模式略有不同。",
                        ProfileRoutingMode.Global => "全局代理：全部系统流量经隧道。",
                        _ => "全部直连与 TUN 模式不兼容。"
                    }
                    : "";
                return string.IsNullOrEmpty(tunRouting) ? tunStatus : $"{tunStatus} {tunRouting}";
            }
            var routing = _snapshot.Phase == EnginePhase.Running && _snapshot.Secured
                ? SelectedRoutingMode switch
                {
                    ProfileRoutingMode.Rule => _routingRules.Rules.Count > 0
                        ? $"规则分流：{_routingRules.Rules.Count} 条自定义规则优先，未命中走内置绕过大陆，其余经隧道。"
                        : "规则分流：Google 与境外经隧道，国内及私有地址直连。",
                    ProfileRoutingMode.Global => "全局代理：全部代理流量经隧道。",
                    _ => "全部直连：本地代理流量直接连接，不进入加密隧道。"
                }
                : "";
            var status = _snapshot.Phase == EnginePhase.Running && _snapshot.Secured
                ? _systemProxy.IsManaged
                    ? $"Windows 系统代理已由 Tsubasa 接管；当前代理 {_snapshot.ProxyAddress}。"
                    : SelectedProfile?.AutoSystemProxy == false
                        ? $"此节点已关闭自动系统代理，Windows 设置未被修改。请将需要代理的应用指向 {_snapshot.ProxyAddress}。"
                        : _proxyAttempted && !string.IsNullOrWhiteSpace(_systemProxyMessage)
                            ? _systemProxyMessage
                            : $"加密隧道已就绪，正在准备接管 Windows 系统代理；当前本地代理 {_snapshot.ProxyAddress}。"
                : _snapshot.Phase == EnginePhase.Running
                    ? "核心已启动，正在与节点握手；加密隧道就绪后才会提供可用的本地代理。"
                    : _snapshot.Phase == EnginePhase.Starting
                        ? "正在启动核心并准备隧道；握手完成后才会公布本地代理地址。"
                        : _snapshot.Phase == EnginePhase.Faulted
                            ? "核心已停止，本地代理当前不可用。请点击右上角「运行日志」查看原因后重试。"
                            : _systemProxy.IsManaged
                                ? "隧道已断开，正在等待恢复原来的 Windows 系统代理设置。"
                                : !string.IsNullOrWhiteSpace(_systemProxyMessage)
                                    ? _systemProxyMessage
                                    : "连接成功后自动接管 Windows 系统代理，断开时恢复原设置；仅影响遵循系统代理的应用，不修改全局路由。";
            return string.IsNullOrEmpty(routing) ? status : $"{status} {routing}";
        }
    }
    public string VersionText => string.IsNullOrEmpty(_snapshot.ControlVersion) ? "核心待命" : $"核心 v{_snapshot.ControlVersion}";
    public string TunnelSummary
    {
        get
        {
            if (SelectedProfile is not { } p) return "";
            var protection = p.HasLook
                ? p.ObfsStateText
                : p.Obfs ? "TLS 混淆已开启" : "TLS 混淆已关闭";
            return $"{p.TransportBadge} · {p.FecStateText} FEC · {protection}";
        }
    }

    private static string HumanBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes} B" : $"{value:0.0} {units[unit]}";
    }

    /// <summary>
    /// Installs a verified core package. The gate prevents a connect action
    /// from racing the file switch; active connections are stopped first.
    /// </summary>
    public async Task<EngineActivationResult> ApplyEngineUpdateAsync(EngineUpdatePackage package,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        await _connectionGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposeStarted, this);
            if (_reconcileTask is not null)
            {
                try { await _reconcileTask.WaitAsync(cancellationToken); } catch { }
            }
            if (_engine.IsActive)
            {
                _userWantsConnected = false;
                _reconnectTimer.Stop();
                _reconnectAttempt = 0;
                _autoRetryExhausted = false;
                _reconnectAgain = false;
                _healthFailures.Reset();
                Log.Info($"安装核心 v{package.Version.Canonical} 前先断开当前连接。");
                try { await _engine.StopAsync(); }
                finally
                {
                    _activeProfileId = null;
                    PollEngine();
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var result = await EngineUpdates.ActivateAsync(package, cancellationToken);
            await SwitchSupervisorAsync(result.Version);
            Log.Info($"连接核心已更新至 v{result.Version.Canonical}；下次连接将使用新核心。");
            return result;
        }
        catch (Exception ex) when (ex is EngineUpdateException or IOException or UnauthorizedAccessException)
        {
            Log.Error($"核心更新未应用：{ex.Message}");
            throw;
        }
        finally { _connectionGate.Release(); }
    }

    public async Task<EngineActivationResult> RollbackEngineAsync(CancellationToken cancellationToken = default)
    {
        await _connectionGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposeStarted, this);
            if (_reconcileTask is not null)
            {
                try { await _reconcileTask.WaitAsync(cancellationToken); } catch { }
            }
            if (_engine.IsActive)
            {
                _userWantsConnected = false;
                _reconnectTimer.Stop();
                _reconnectAttempt = 0;
                _autoRetryExhausted = false;
                _reconnectAgain = false;
                _healthFailures.Reset();
                Log.Info("回滚连接核心前先断开当前连接。");
                try { await _engine.StopAsync(); }
                finally
                {
                    _activeProfileId = null;
                    PollEngine();
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var result = await EngineUpdates.RollbackAsync(cancellationToken);
            await SwitchSupervisorAsync(result.Version);
            Log.Info($"连接核心已回滚至 v{result.Version.Canonical}；下次连接将使用该版本。");
            return result;
        }
        finally { _connectionGate.Release(); }
    }

    /// <summary>Runs safe local repairs and returns a human-readable summary.</summary>
    public async Task<string> RunRepairAsync(CancellationToken cancellationToken = default)
    {
        if (_snapshot.Phase is EnginePhase.Starting or EnginePhase.Stopping)
            return "连接正在启动、切换或停止，请等待操作结束后再执行一键修复。";
        var report = await _repairService.RunAsync(IsEngineActive, cancellationToken);
        var proxyDetail = report.Items.FirstOrDefault(item => item.Name == "系统代理")?.Detail;
        if (!string.IsNullOrWhiteSpace(proxyDetail)) _systemProxyMessage = proxyDetail;
        Timeline.AddEvent(DateTimeOffset.UtcNow, "一键修复",
            $"已修复 {report.FixedCount} 项，提示 {report.WarningCount} 项，需处理 {report.FailureCount} 项");
        Log.Info($"一键修复结果：{report.Items.Count(item => item.Status == RepairItemStatus.Fixed)} 项已修复，" +
                 $"{report.Items.Count(item => item.Status == RepairItemStatus.Failed)} 项需处理。");
        OnPropertyChanged(string.Empty);
        return report.ToText();
    }

    /// <summary>Builds a sanitized report and stores it under the local diagnostics directory.</summary>
    public async Task<(string Report, string FilePath)> RunDiagnosticsAsync(AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var snapshot = _engine.Snapshot();
        bool? localProxyReachable = null;
        if (snapshot.Phase == EnginePhase.Running && snapshot.Secured &&
            TryParseProxyAddress(snapshot.ProxyAddress, out var proxyHost, out var proxyPort))
        {
            try
            {
                using var tcp = new TcpClient();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(800);
                await tcp.ConnectAsync(proxyHost, proxyPort, cts.Token);
                localProxyReachable = tcp.Connected;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { localProxyReachable = false; }
            catch (SocketException) { localProxyReachable = false; }
        }

        var networks = new List<string>();
        bool networkAvailable;
        try
        {
            networkAvailable = NetworkInterface.GetIsNetworkAvailable();
            foreach (var group in NetworkInterface.GetAllNetworkInterfaces()
                         .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                                     n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                         .GroupBy(n => n.NetworkInterfaceType.ToString()))
                networks.Add($"{group.Key} × {group.Count()}");
        }
        catch (NetworkInformationException) { networkAvailable = false; }

        var sensitive = new List<string>();
        void AddSensitive(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) sensitive.Add(value.Trim());
        }
        foreach (var profile in Profiles)
        {
            AddSensitive(profile.Name);
            AddSensitive(profile.Sni);
            foreach (var server in profile.Servers)
            {
                AddSensitive(server);
                AddSensitive(ExtractServerHost(server));
            }
        }

        var selected = SelectedProfile;
        var nodeConfiguration = selected is null ? "" : DescribeProfileConfiguration(selected);
        var theme = settings.Theme switch
        {
            AppTheme.Light => "浅色",
            AppTheme.System => $"跟随系统（当前 {(ThemeManager.Current == AppTheme.Light ? "浅色" : "深色")}）",
            _ => "深色"
        };
        var closeAction = settings.CloseAction == CloseWindowAction.Minimize ? "最小化到系统托盘" : "直接退出";
        var engineDirectory = Path.GetDirectoryName(_engine.BinaryPath) ?? "";
        var winDivertState =
            new[] { "WinDivert.dll", "WinDivert64.sys" }.All(name => File.Exists(Path.Combine(engineDirectory, name)))
                ? "2.2.2 x64 文件齐全"
                : "缺少 WinDivert.dll 或 WinDivert64.sys";
        var elevationState = snapshot.ConnectionMode == EngineConnectionMode.Tun
            ? "TUN 使用管理员引擎宿主（非提权主界面）"
            : SelectedProfile is { } diagnosticProfile
              && EngineCompatibility.RequiresElevation(_connectionMode, diagnosticProfile)
                ? "Fake-TCP 使用管理员引擎宿主（按需 UAC）"
                : "当前连接不需要管理员权限";
        var adapters = NetworkConflictDetector.ActiveVpnAdapters();
        var tunnelAdapterState = adapters.Count == 0 ? "未发现已知虚拟网卡" : string.Join("；", adapters);
        var report = DiagnosticReportBuilder.Build(new DiagnosticReportInput
        {
            AppVersion = _appVersion,
            GeneratedAt = DateTimeOffset.Now,
            DataDirectory = DataDirectory,
            EngineBinaryPath = _engine.BinaryPath,
            EngineBinaryExists = File.Exists(_engine.BinaryPath),
            EnginePhase = snapshot.Phase.ToString(),
            ConnectionMode = _connectionMode == EngineConnectionMode.Tun ? "TUN 全流量" : "系统代理",
            ElevationState = elevationState,
            WinDivertState = winDivertState,
            TunnelAdapterState = tunnelAdapterState,
            Secured = snapshot.Secured,
            CoreVersion = snapshot.ControlVersion,
            ProxyAddress = snapshot.ProxyAddress,
            SmartRouting = snapshot.SmartRouting,
            RttMs = snapshot.RttMs,
            LossPercent = snapshot.LossPercent,
            BytesUp = snapshot.BytesUp,
            BytesDown = snapshot.BytesDown,
            Problem = snapshot.Problem,
            Error = snapshot.Error,
            NodeCount = Profiles.Count,
            NodeConfiguration = nodeConfiguration,
            AutoReconnectEnabled = _autoReconnectEnabled,
            AutoReconnectAttempt = _reconnectAttempt,
            AutoConnectOnStartup = settings.AutoConnectOnStartup,
            LaunchAtStartup = settings.LaunchAtStartup,
            Theme = theme,
            CloseAction = closeAction,
            SystemProxyManaged = _systemProxy.IsManaged,
            SystemProxyMessage = _systemProxyMessage,
            LocalProxyReachable = localProxyReachable,
            NetworkAvailable = networkAvailable,
            Networks = networks,
            SensitiveValues = sensitive,
            LogTail = Log.ReadTail(160)
        });

        var directory = Path.Combine(DataDirectory, "diagnostics");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"TsubasaDesk-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt");
        await File.WriteAllTextAsync(path, report, new UTF8Encoding(false), cancellationToken);
        Log.Info("已生成脱敏诊断报告。");
        return (report, path);
    }

    private static string DescribeProfileConfiguration(TunnelProfile profile)
    {
        var protection = profile.HasLook
            ? $"流量伪装 {profile.Look.ToUpperInvariant()}"
            : profile.Obfs ? "TLS 混淆 开启" : "混淆 关闭";
        var fec = profile.Fec ? $"开启(Gen={profile.FecGen}, Min={profile.FecMin})" : "关闭";
        return $"传输 {TunnelProfile.NormalizeTransport(profile.Transport).ToUpperInvariant()}, {protection}, FEC {fec}, HARQ {(profile.Harq ? "开启" : "关闭")}, " +
               $"并发路径 {profile.Paths}, WireMtu {profile.WireMtu}, TunMtu {profile.TunMtu}, " +
               $"屏蔽 IPv6 {(profile.BlockIPv6 ? "是" : "否")}, keepalive {profile.KeepaliveSeconds}s, " +
               $"自动系统代理 {(profile.AutoSystemProxy ? "开启" : "关闭")}, 分流模式 {RoutingModeLabel(profile.EffectiveRoutingMode)}, 出口数 {profile.Servers.Count}, " +
               $"服务端核心 {(string.IsNullOrWhiteSpace(profile.ServerCore) ? "未知" : profile.ServerCore)}, 服务端连续端口 {(profile.ServerPorts > 0 ? $"{profile.ServerPorts} 个" : "未提供")}";
    }

    private static string RoutingModeLabel(ProfileRoutingMode mode) => mode switch
    {
        ProfileRoutingMode.Rule => "规则分流",
        ProfileRoutingMode.Global => "全局代理",
        _ => "全部直连"
    };

    private static string ExtractServerHost(string server)
    {
        var value = server.Trim();
        if (value.StartsWith('['))
        {
            var end = value.IndexOf(']');
            return end > 1 ? value[1..end] : value;
        }
        var colon = value.LastIndexOf(':');
        return colon > 0 ? value[..colon] : value;
    }

    private static bool TryParseProxyAddress(string address, out string host, out int port)
    {
        host = "";
        port = 0;
        var value = address.Trim();
        var colon = value.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(value[(colon + 1)..], out port)) return false;
        host = value[..colon].Trim('[', ']');
        return !string.IsNullOrWhiteSpace(host) && port is > 0 and <= 65535;
    }

    private async Task SwitchSupervisorAsync(EngineVersion version)
    {
        var previous = _engine;
        var binary = EngineUpdates.ResolveInstalledBinary();
        if (!File.Exists(binary))
        {
            await previous.DisposeAsync();
            _engine = CreateEngineSession(binary);
            _snapshot = _engine.Snapshot();
            _activeProfileId = null;
            PollEngine();
            throw new EngineUpdateException($"已选择 v{version.Canonical}，但找不到核心文件，请回滚或重新安装。");
        }
        await previous.DisposeAsync();
        _engine = CreateEngineSession(binary);
        _snapshot = _engine.Snapshot();
        _activeProfileId = null;
        OnPropertyChanged(string.Empty);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposeStarted) return;
        _disposeStarted = true;
        _userWantsConnected = false;
        _reconnectTimer.Stop();
        _healthTimer.Stop();
        ThemeManager.ThemeChanged -= OnThemeChanged;
        _timer.Stop();
        Log.Info("Tsubasa Desk 正在退出…");
        if (_reconcileTask is not null)
        {
            try { await _reconcileTask; } catch { /* Shutdown still releases the engine below. */ }
        }
        await _connectionGate.WaitAsync();
        try
        {
            await _engine.DisposeAsync();
            if (_systemProxy.IsManaged || _systemProxy.HasPendingRollback)
            {
                var restored = _systemProxy.TryDisable(out var message);
                if (restored) Log.Info(message); else Log.Error(message);
            }
            Log.Info("Tsubasa Desk 已退出。");
        }
        finally
        {
            _connectionGate.Release();
            EngineUpdates.Dispose();
            AppUpdates.Dispose();
            _subscriptionClient.Dispose();
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(SystemProxyRuleBrush));
    }
}
