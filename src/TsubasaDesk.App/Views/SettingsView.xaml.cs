using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TsubasaDesk.App.ViewModels;
using TsubasaDesk.Core.Engine;
using TsubasaDesk.Core.Settings;
using TsubasaDesk.Core.Updates;

namespace TsubasaDesk.App.Views;

public partial class SettingsView : UserControl
{
    private readonly SettingsStore _settingsStore;
    private readonly StartupRegistration _startup;
    private readonly AppSettings _settings;
    private readonly MainViewModel? _viewModel;
    private readonly EngineUpdateService? _updates;
    private CancellationTokenSource? _updateOperation;
    private EngineUpdateCheck? _availableUpdate;
    private EngineUpdatePackage? _preparedUpdate;
    private bool _ready;
    private bool _busy;
    private bool _closed;
    private bool? _compactLayout;

    public SettingsView(SettingsStore settingsStore, StartupRegistration startup, AppSettings settings,
        MainViewModel? viewModel = null)
    {
        _settingsStore = settingsStore;
        _startup = startup;
        _settings = settings;
        _viewModel = viewModel;
        _updates = viewModel?.EngineUpdates;
        InitializeComponent();
        LoadControls();
        Loaded += SettingsView_Loaded;
        SizeChanged += (_, _) => ApplyResponsiveLayout();
    }

    private void ApplyResponsiveLayout()
    {
        if (SettingsGrid is null) return;
        var compact = ActualWidth < 720;
        if (_compactLayout == compact) return;
        _compactLayout = compact;
        SettingsGrid.ColumnDefinitions[0].Width = compact ? new GridLength(1, GridUnitType.Star) : new GridLength(184);
        SettingsGrid.ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(44);
        SettingsGrid.ColumnDefinitions[2].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        SubNavPanel.Orientation = compact ? Orientation.Horizontal : Orientation.Vertical;
        Grid.SetColumn(SubNavPanel, 0);
        Grid.SetRow(SubNavPanel, 0);
        Grid.SetColumn(SettingsContentPanel, compact ? 0 : 2);
        Grid.SetRow(SettingsContentPanel, compact ? 1 : 0);
        SettingsContentPanel.Margin = compact ? new Thickness(0, 20, 0, 0) : new Thickness(0);
    }

    private void LoadControls()
    {
        _ready = false;
        InstalledAppText.Text = _viewModel is null ? "当前版本未知" : $"当前版本 v{_viewModel.AppVersion}";
        try
        {
            // The per-user Run entry is the source of truth for this switch.
            _settings.LaunchAtStartup = _startup.IsEnabled();
            StartupToggle.IsChecked = _settings.LaunchAtStartup;
        }
        catch (Exception ex)
        {
            App.LogError("StartupRegistration.Read", ex);
            StartupToggle.IsChecked = _settings.LaunchAtStartup;
            ShowFeedback("暂时无法读取开机自启动状态，请检查当前用户的启动项权限。", true);
        }
        DarkThemeOption.IsChecked = _settings.Theme == AppTheme.Dark;
        LightThemeOption.IsChecked = _settings.Theme == AppTheme.Light;
        SystemThemeOption.IsChecked = _settings.Theme == AppTheme.System;
        AutoReconnectToggle.IsChecked = _settings.AutoReconnect;
        SystemProxyOption.IsChecked = _settings.ConnectionMode == EngineConnectionMode.SystemProxy;
        TunOption.IsChecked = _settings.ConnectionMode == EngineConnectionMode.Tun;
        AutoConnectToggle.IsEnabled = _settings.LaunchAtStartup;
        AutoConnectToggle.IsChecked = _settings.LaunchAtStartup && _settings.AutoConnectOnStartup;
        MinimizeOption.IsChecked = _settings.CloseAction == CloseWindowAction.Minimize;
        ExitOption.IsChecked = _settings.CloseAction == CloseWindowAction.Exit;
        _ready = true;
    }

    private async void SettingsView_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyResponsiveLayout();
        (DarkThemeOption.IsChecked == true ? DarkThemeOption
            : LightThemeOption.IsChecked == true ? LightThemeOption : SystemThemeOption).Focus();
        RefreshRollbackButton();
        if (_updates is null)
        {
            InstalledEngineText.Text = "当前会话无法读取连接核心版本。";
            CheckEngineUpdateButton.IsEnabled = false;
            return;
        }
        var operation = BeginUpdateOperation();
        try
        {
            var version = await _updates.GetInstalledVersionAsync(operation.Token);
            if (_closed || operation.IsCancellationRequested) return;
            InstalledEngineText.Text = version is null ? "无法读取当前核心版本" : $"当前已安装 v{version.Canonical} · Yamabiko";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _viewModel?.Log.Error($"读取连接核心版本失败：{ex.Message}");
            if (!_closed) InstalledEngineText.Text = "无法读取当前核心版本";
        }
        finally
        {
            CompleteUpdateOperation(operation);
            if (!_closed) RefreshRollbackButton();
        }
    }

    public void CancelPending()
    {
        _closed = true;
        try { _updateOperation?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private CancellationTokenSource BeginUpdateOperation()
    {
        try { _updateOperation?.Cancel(); } catch (ObjectDisposedException) { }
        var operation = new CancellationTokenSource();
        _updateOperation = operation;
        return operation;
    }

    private void CompleteUpdateOperation(CancellationTokenSource operation)
    {
        if (ReferenceEquals(_updateOperation, operation)) _updateOperation = null;
        operation.Dispose();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        CheckEngineUpdateButton.IsEnabled = !busy && _updates is not null;
        CheckEngineUpdateButton.Content = busy ? "请稍候…" : "检查更新";
        EngineUpdateActionButton.IsEnabled = !busy;
        RefreshRollbackButton();
    }

    private void RefreshRollbackButton()
    {
        var canRollback = false;
        if (_updates is not null)
        {
            try { canRollback = _updates.CanRollback(); }
            catch (Exception ex) { _viewModel?.Log.Warn($"读取核心回滚状态失败：{ex.Message}"); }
        }
        EngineRollbackButton.Visibility = canRollback ? Visibility.Visible : Visibility.Collapsed;
        EngineRollbackButton.IsEnabled = !_busy;
    }

    private void ShowUpdateMessage(string title, string detail, bool isError = false)
    {
        EngineUpdatePanel.Visibility = Visibility.Visible;
        EngineUpdateTitle.Text = title;
        EngineUpdateTitle.SetResourceReference(TextBlock.ForegroundProperty, isError ? "ErrorTextBrush" : "TextBrush");
        EngineUpdateDetail.Text = detail;
    }

    private static string DescribeUpdateError(Exception ex)
        => ex is EngineUpdateException or IOException or UnauthorizedAccessException
            ? ex.Message
            : $"无法连接官方更新服务：{ex.Message}";

    private async void CheckEngineUpdate_Click(object sender, RoutedEventArgs e) => await CheckForEngineUpdateAsync();

    private async Task CheckForEngineUpdateAsync()
    {
        if (_busy || _closed || _updates is null) return;
        var operation = BeginUpdateOperation();
        var token = operation.Token;
        _availableUpdate = null;
        _preparedUpdate = null;
        SetBusy(true);
        EngineUpdateProgress.Visibility = Visibility.Collapsed;
        EngineUpdateProgress.Value = 0;
        EngineUpdateActionButton.Visibility = Visibility.Collapsed;
        ShowUpdateMessage("正在检查官方稳定版…", "正在查询 AFK-in-RL/yamabiko 的正式 Release，不会修改当前核心。");
        ShowFeedback("正在检查连接核心更新…");
        try
        {
            var check = await _updates.CheckForUpdateAsync(token);
            if (_closed || token.IsCancellationRequested) return;
            _availableUpdate = check;
            InstalledEngineText.Text = $"当前已安装 v{check.CurrentVersion.Canonical} · Yamabiko";
            if (check.HasUpdate)
            {
                var published = check.Release.PublishedAt?.ToLocalTime().ToString("yyyy-MM-dd") ?? "日期未知";
                var megabytes = check.Release.Archive.SizeBytes / (1024d * 1024d);
                ShowUpdateMessage($"发现新版本 v{check.LatestVersion.Canonical}",
                    $"当前 v{check.CurrentVersion.Canonical} → 最新 v{check.LatestVersion.Canonical} · 发布于 {published} · 安装包约 {megabytes:0.0} MB。{Environment.NewLine}可先下载并校验；安装前不会改动当前核心，若正在连接会先询问并断开。");
                EngineUpdateActionButton.Content = "下载并校验";
                EngineUpdateActionButton.Visibility = Visibility.Visible;
                ShowFeedback("发现新的官方核心版本，可先下载并校验。");
            }
            else
            {
                ShowUpdateMessage("连接核心已是最新版本", $"当前 v{check.CurrentVersion.Canonical} 已是官方最新稳定版。更新只检查本机核心，不会修改节点或凭据。");
                ShowFeedback("连接核心已是最新版本。");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!_closed)
            {
                ShowUpdateMessage("已取消检查", "当前核心未做任何更改。");
                ShowFeedback("已取消检查。");
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _viewModel?.Log.Error($"检查核心更新失败：{ex.Message}");
                ShowUpdateMessage("检查更新失败", DescribeUpdateError(ex) + Environment.NewLine + "当前核心和连接均未更改。", true);
                ShowFeedback("无法检查更新，当前核心未更改。", true);
            }
        }
        finally
        {
            CompleteUpdateOperation(operation);
            if (!_closed) SetBusy(false);
        }
    }

    private async void EngineUpdateAction_Click(object sender, RoutedEventArgs e) => await RunEngineUpdateActionAsync();

    private async Task RunEngineUpdateActionAsync()
    {
        if (_busy || _closed || _updates is null) return;
        if (_preparedUpdate is not null)
        {
            await InstallPreparedUpdateAsync(_preparedUpdate);
            return;
        }
        if (_availableUpdate is { HasUpdate: true } check)
            await DownloadUpdateAsync(check);
    }

    private async Task DownloadUpdateAsync(EngineUpdateCheck check)
    {
        var updates = _updates;
        if (updates is null) return;
        var operation = BeginUpdateOperation();
        var token = operation.Token;
        SetBusy(true);
        EngineUpdateActionButton.Visibility = Visibility.Collapsed;
        EngineUpdateProgress.Value = 0;
        EngineUpdateProgress.Visibility = Visibility.Visible;
        ShowUpdateMessage($"正在下载 v{check.LatestVersion.Canonical}…", "正在从官方 Release 下载 Windows 核心包，并校验 SHA-256；尚未修改当前核心。");
        ShowFeedback("正在下载并校验核心更新…");
        var progress = new Progress<double>(value =>
        {
            if (!_closed && _busy) EngineUpdateProgress.Value = Math.Clamp(value * 100d, 0d, 100d);
        });
        try
        {
            var package = await updates.PrepareAsync(check, progress, token);
            if (_closed || token.IsCancellationRequested) return;
            _preparedUpdate = package;
            _viewModel?.Log.Info($"核心更新 v{package.Version.Canonical} 已下载并通过 SHA-256 校验，等待安装。");
            EngineUpdateProgress.Value = 100;
            var wasActive = _viewModel?.IsEngineActive == true;
            ShowUpdateMessage($"v{package.Version.Canonical} 已下载并通过校验",
                $"官方核心包 SHA-256 校验通过，已写入隔离版本目录。{(wasActive ? "当前仍在连接；点击「安装更新」后会先断开连接。" : "点击「安装更新」切换到新核心；安装前不会改动当前版本。")}");
            EngineUpdateActionButton.Content = "安装更新";
            EngineUpdateActionButton.Visibility = Visibility.Visible;
            ShowFeedback("更新已就绪，安装前不会改动当前核心。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!_closed)
            {
                EngineUpdateActionButton.Content = "重新下载";
                EngineUpdateActionButton.Visibility = Visibility.Visible;
                EngineUpdateProgress.Visibility = Visibility.Collapsed;
                ShowUpdateMessage("已取消下载", "当前核心版本未更改，没有安装任何文件更改。");
                ShowFeedback("已取消下载，当前核心未更改。");
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _viewModel?.Log.Error($"下载核心更新 v{check.LatestVersion.Canonical} 失败：{ex.Message}");
                EngineUpdateActionButton.Content = "重试下载";
                EngineUpdateActionButton.Visibility = Visibility.Visible;
                EngineUpdateProgress.Visibility = Visibility.Collapsed;
                ShowUpdateMessage("下载或校验失败", DescribeUpdateError(ex) + Environment.NewLine + "当前核心版本未更改。", true);
                ShowFeedback("更新未下载完成，当前核心未更改。", true);
            }
        }
        finally
        {
            CompleteUpdateOperation(operation);
            if (!_closed) SetBusy(false);
        }
    }

    private async Task InstallPreparedUpdateAsync(EngineUpdatePackage package)
    {
        if (_viewModel is null)
        {
            ShowFeedback("当前无法访问主窗口的连接控制，未安装更新。", true);
            return;
        }
        var active = _viewModel.IsEngineActive;
        var confirm = new ConfirmWindow(
            active ? "断开连接并安装更新？" : $"安装连接核心 v{package.Version.Canonical}？",
            active
                ? $"安装 v{package.Version.Canonical} 前需要先断开当前连接，并恢复本次会话接管的 Windows 系统代理。\n安装后客户端保持断开，关闭设置后重新连接即可使用新核心；旧版本会保留供回滚。"
                : $"将 v{package.Version.Canonical} 切换为客户端使用的核心版本，不会修改节点、密码或远端服务器。\n下次连接生效；旧版本会保留，可在设置中回滚。",
            active ? "断开并安装" : "确认安装") { Owner = Window.GetWindow(this) };
        if (confirm.ShowDialog() != true) return;

        var operation = BeginUpdateOperation();
        var token = operation.Token;
        SetBusy(true);
        EngineUpdateActionButton.Visibility = Visibility.Collapsed;
        EngineUpdateProgress.Visibility = Visibility.Collapsed;
        ShowUpdateMessage($"正在安装 v{package.Version.Canonical}…",
            active ? "正在断开当前连接并切换核心版本目录。" : "正在校验并切换核心版本目录。");
        ShowFeedback("正在安装核心更新…");
        try
        {
            var result = await _viewModel.ApplyEngineUpdateAsync(package, token);
            _preparedUpdate = null;
            _availableUpdate = null;
            if (!_closed)
            {
                InstalledEngineText.Text = $"当前已安装 v{result.Version.Canonical} · Yamabiko";
                ShowUpdateMessage($"核心已更新至 v{result.Version.Canonical}",
                    active
                        ? "当前连接已按确认断开。关闭设置后重新连接即可使用新核心；旧版本已保留，可通过「回滚」恢复。"
                        : "下次连接将使用新核心。旧版本已保留，可通过「回滚」恢复。");
                ShowFeedback($"核心 v{result.Version.Canonical} 已安装，重启连接后生效。");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!_closed)
            {
                EngineUpdateActionButton.Content = "安装更新";
                EngineUpdateActionButton.Visibility = Visibility.Visible;
                ShowUpdateMessage("已取消安装", "已下载的更新仍保留，当前核心版本未更改。");
                ShowFeedback("已取消安装，当前核心未更改。");
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _viewModel.Log.Error($"安装核心更新 v{package.Version.Canonical} 失败：{ex.Message}");
                EngineUpdateActionButton.Content = "重试安装";
                EngineUpdateActionButton.Visibility = Visibility.Visible;
                ShowUpdateMessage("安装更新失败", ex.Message + Environment.NewLine + "当前核心版本未切换。", true);
                ShowFeedback("安装失败，当前核心版本未切换。", true);
            }
        }
        finally
        {
            CompleteUpdateOperation(operation);
            if (!_closed) SetBusy(false);
        }
    }

    private async void EngineRollback_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed || _updates is null || _viewModel is null) return;
        var active = _viewModel.IsEngineActive;
        var confirm = new ConfirmWindow(
            active ? "回滚核心并断开连接？" : "回滚连接核心？",
            active
                ? "回滚前需要先断开当前连接，并恢复本次会话接管的 Windows 系统代理。\n回滚后客户端保持断开，下次连接使用旧核心；节点和密码不会被修改。"
                : "将客户端切换回更新前保留的核心版本，不会修改节点、密码或远端服务器。\n回滚后下次连接生效，原版本仍保留以便再次切换。",
            active ? "断开并回滚" : "确认回滚") { Owner = Window.GetWindow(this) };
        if (confirm.ShowDialog() != true) return;

        var operation = BeginUpdateOperation();
        var token = operation.Token;
        SetBusy(true);
        EngineUpdateActionButton.Visibility = Visibility.Collapsed;
        EngineUpdateProgress.Visibility = Visibility.Collapsed;
        ShowUpdateMessage("正在回滚连接核心…", active ? "正在断开当前连接并校验回滚目标版本。" : "正在校验保留的核心版本并切换选择。");
        ShowFeedback("正在回滚核心…");
        try
        {
            var result = await _viewModel.RollbackEngineAsync(token);
            _preparedUpdate = null;
            _availableUpdate = null;
            if (!_closed)
            {
                InstalledEngineText.Text = $"当前已安装 v{result.Version.Canonical} · Yamabiko";
                ShowUpdateMessage($"已回滚至 v{result.Version.Canonical}",
                    active
                        ? "当前连接已按确认断开。关闭设置后重新连接即可使用回滚后的核心；原版本仍保留，可再次切换。"
                        : "下次连接将使用回滚后的核心。原版本仍保留，可再次点击「回滚」切换。");
                ShowFeedback($"已回滚至核心 v{result.Version.Canonical}，下次连接生效。");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!_closed)
            {
                ShowUpdateMessage("已取消回滚", "当前核心版本未更改。");
                ShowFeedback("已取消回滚。");
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _viewModel.Log.Error($"回滚连接核心失败：{ex.Message}");
                ShowUpdateMessage("回滚失败", ex.Message + Environment.NewLine + "当前核心版本未切换。", true);
                ShowFeedback("回滚失败，当前核心版本未更改。", true);
            }
        }
        finally
        {
            CompleteUpdateOperation(operation);
            if (!_closed) SetBusy(false);
        }
    }

    private void ThemeOption_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not FrameworkElement { Tag: string tag }) return;
        var theme = tag switch
        {
            nameof(AppTheme.Light) => AppTheme.Light,
            nameof(AppTheme.System) => AppTheme.System,
            _ => AppTheme.Dark
        };
        if (_settings.Theme == theme) return;
        try { ThemeManager.Apply(theme); }
        catch (Exception)
        {
            ShowFeedback("无法加载所选主题，已保留当前外观。", true);
            return;
        }
        _settings.Theme = theme;
        if (TrySaveSettings())
        {
            ShowFeedback(theme switch
            {
                AppTheme.Light => "已切换到浅色主题。",
                AppTheme.System => $"已切换到跟随系统（当前 {(ThemeManager.Current == AppTheme.Light ? "浅色" : "深色")}）。",
                _ => "已切换到深色主题。"
            });
        }
    }

    private bool ApplyStartupRegistration(bool enabled, bool showError)
    {
        var previous = _settings.LaunchAtStartup;
        try
        {
            _startup.SetEnabled(enabled);
            var actual = _startup.IsEnabled();
            if (actual != enabled) throw new InvalidOperationException("The startup registration did not persist.");
            _settings.LaunchAtStartup = actual;
            return true;
        }
        catch (Exception ex)
        {
            App.LogError("StartupRegistration.Write", ex);
            _settings.LaunchAtStartup = previous;
            if (showError)
            {
                _ready = false;
                try
                {
                    StartupToggle.IsChecked = previous;
                    AutoConnectToggle.IsEnabled = previous;
                }
                catch (Exception) { }
                _ready = true;
                ShowFeedback("无法更改开机自启动，请检查当前用户的启动项权限后重试。", true);
            }
            return false;
        }
    }

    private void StartupToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        var enabled = StartupToggle.IsChecked == true;
        if (_settings.LaunchAtStartup == enabled) return;
        if (!ApplyStartupRegistration(enabled, true)) return;
        AutoConnectToggle.IsEnabled = enabled;
        var message = enabled ? "已开启开机自启动。" : "已关闭开机自启动。";
        if (!enabled && _settings.AutoConnectOnStartup)
        {
            _settings.AutoConnectOnStartup = false;
            _ready = false;
            AutoConnectToggle.IsChecked = false;
            _ready = true;
            message = "已关闭开机自启动和开机自动连接。";
        }
        if (TrySaveSettings()) ShowFeedback(message);
    }

    private void AutoConnectToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        var enabled = AutoConnectToggle.IsChecked == true;
        if (_settings.AutoConnectOnStartup == enabled) return;
        if (enabled && !_settings.LaunchAtStartup)
        {
            if (!ApplyStartupRegistration(true, false))
            {
                _ready = false;
                AutoConnectToggle.IsChecked = false;
                _ready = true;
                ShowFeedback("无法开启开机自启动，因此未开启开机自动连接。", true);
                return;
            }
            _settings.LaunchAtStartup = true;
            _ready = false;
            StartupToggle.IsChecked = true;
            AutoConnectToggle.IsEnabled = true;
            _ready = true;
        }
        _settings.AutoConnectOnStartup = enabled;
        if (TrySaveSettings())
            ShowFeedback(enabled ? "已开启开机自动连接：登录 Windows 后将自动连接上次选择的节点并隐藏到托盘。" : "已关闭开机自动连接。");
    }

    private void ConnectionMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not FrameworkElement { Tag: string tag }) return;
        var mode = string.Equals(tag, nameof(EngineConnectionMode.Tun), StringComparison.Ordinal)
            ? EngineConnectionMode.Tun
            : EngineConnectionMode.SystemProxy;
        if (_settings.ConnectionMode == mode) return;
        if (_viewModel?.IsEngineActive == true)
        {
            _ready = false;
            SystemProxyOption.IsChecked = _settings.ConnectionMode == EngineConnectionMode.SystemProxy;
            TunOption.IsChecked = _settings.ConnectionMode == EngineConnectionMode.Tun;
            _ready = true;
            ShowFeedback("请先断开当前连接，再切换系统代理或 TUN 连接方式。", true);
            return;
        }
        _settings.ConnectionMode = mode;
        _viewModel?.SetConnectionMode(mode);
        if (TrySaveSettings())
            ShowFeedback(mode == EngineConnectionMode.Tun
                ? "已切换为 TUN 全流量；连接时可能请求管理员授权。"
                : "已切换为系统代理连接方式。");
    }

    private void AutoReconnectToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        var enabled = AutoReconnectToggle.IsChecked == true;
        if (_settings.AutoReconnect == enabled) return;
        _settings.AutoReconnect = enabled;
        _viewModel?.SetAutoReconnectEnabled(enabled);
        if (TrySaveSettings())
        {
            ShowFeedback(enabled
                ? "已开启断线自动重连：网络变化或隧道异常时会自动恢复连接。"
                : "已关闭断线自动重连。");
        }
    }

    private void CloseOption_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not FrameworkElement { Tag: string tag }) return;
        var action = string.Equals(tag, nameof(CloseWindowAction.Exit), StringComparison.Ordinal) ? CloseWindowAction.Exit : CloseWindowAction.Minimize;
        if (_settings.CloseAction == action) return;
        _settings.CloseAction = action;
        if (TrySaveSettings()) ShowFeedback(action == CloseWindowAction.Minimize ? "关闭主窗口时将隐藏到系统托盘并保持连接；右键托盘图标可选择退出。" : "关闭主窗口时将安全断开并退出。");
    }

    private bool TrySaveSettings()
    {
        try
        {
            _settingsStore.Save(_settings);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            App.LogError("Settings.Save", ex);
            ShowFeedback("设置已在本次运行中生效，但无法写入本机设置文件。", true);
            return false;
        }
    }

    private void ShowFeedback(string message, bool isError = false)
    {
        FeedbackText.Text = message;
        FeedbackText.SetResourceReference(TextBlock.ForegroundProperty, isError ? "ErrorTextBrush" : "SuccessTextBrush");
    }

    private void OpenAppUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            ShowFeedback("当前窗口无法访问桌面程序更新服务。", true);
            return;
        }
        var window = new AppUpdateWindow(_viewModel) { Owner = Window.GetWindow(this) };
        window.ShowDialog();
    }

    private void SubNav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;
        ConnGroup.Visibility = tag == "conn" ? Visibility.Visible : Visibility.Collapsed;
        GeneralGroup.Visibility = tag == "general" ? Visibility.Visible : Visibility.Collapsed;
        AboutGroup.Visibility = tag == "about" ? Visibility.Visible : Visibility.Collapsed;
        SettingsScroll.ScrollToTop();
    }

    private void Logs_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main) main.OpenLogsWindow();
        else if (_viewModel is not null)
            new LogsWindow(_viewModel.Log) { Owner = Window.GetWindow(this) }.Show();
    }

    private void Diagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main) main.OpenDiagnosticsWindow();
        else if (_viewModel is not null)
            new DiagnosticsWindow(_viewModel, _settings) { Owner = Window.GetWindow(this) }.Show();
    }

    /// <summary>Keeps the segmented theme control in sync with the sidebar shortcut.</summary>
    public void SyncThemeSelection()
    {
        var ready = _ready;
        _ready = false;
        var requested = ThemeManager.RequestedTheme;
        DarkThemeOption.IsChecked = requested == AppTheme.Dark;
        LightThemeOption.IsChecked = requested == AppTheme.Light;
        SystemThemeOption.IsChecked = requested == AppTheme.System;
        _ready = ready;
    }
}
