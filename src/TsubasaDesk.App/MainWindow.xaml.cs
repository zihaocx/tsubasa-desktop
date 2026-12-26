using System.ComponentModel;
using System.IO;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using TsubasaDesk.App.ViewModels;
using TsubasaDesk.App.Views;
using TsubasaDesk.Core.Settings;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace TsubasaDesk.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _toastTimer;
    private readonly SettingsStore _settingsStore;
    private readonly StartupRegistration _startup;
    private readonly AppSettings _settings;
    private bool _closeAfterShutdown;
    private bool _isSessionEnding;
    private bool _lastToastError;
    private LogsWindow? _logsWindow;
    private SettingsWindow? _settingsWindow;
    private DiagnosticsWindow? _diagnosticsWindow;
    private SubscriptionWindow? _subscriptionWindow;
    private NodeTestWindow? _nodeTestWindow;
    private RoutingWindow? _routingWindow;
    private HistoryWindow? _historyWindow;
    private readonly Forms.ContextMenuStrip _trayMenu;
    private readonly Forms.NotifyIcon _trayIcon;
    private readonly Drawing.Icon _trayIconImage;
    private readonly DispatcherTimer _networkDebounceTimer;
    private readonly bool _startHidden;
    private string _networkReason = "网络环境发生变化";
    private string _lastTrayText = "";
    private bool _exitingFromTray;
    private bool _powerEventsSubscribed;

    public MainWindow(string? initialLink = null) : this(initialLink, new SettingsStore(), null, false) { }

    internal MainWindow(string? initialLink, SettingsStore settingsStore, AppSettings? loadedSettings, bool startHidden = false)
    {
        InitializeComponent();
        _startHidden = startHidden;
        _settingsStore = settingsStore;
        _settings = loadedSettings ?? _settingsStore.Load();
        if (ThemeManager.RequestedTheme != _settings.Theme) ThemeManager.Apply(_settings.Theme);
        _startup = CreateStartupRegistration();
        if (Application.Current is not null) Application.Current.SessionEnding += OnSessionEnding;
        ThemeManager.ThemeChanged += OnThemeChanged;
        try { _vm = new MainViewModel(); }
        catch (Exception ex)
        {
            MessageBox.Show("无法打开本机节点库。\r\n\r\n" + ex.Message, "Tsubasa Desk", MessageBoxButton.OK, MessageBoxImage.Error);
            Application.Current?.Shutdown(1);
            throw;
        }
        DataContext = _vm;
        _vm.Notice += ShowToast;
        _trayMenu = new Forms.ContextMenuStrip
        {
            ShowImageMargin = false,
            ShowCheckMargin = true
        };
        _trayMenu.Opening += OnTrayMenuOpening;
        _trayIconImage = CreateTrayIcon();
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _trayIconImage,
            Text = "Tsubasa Desk",
            ContextMenuStrip = _trayMenu,
            Visible = false
        };
        _trayIcon.MouseClick += OnTrayMouseClick;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.SetAutoReconnectEnabled(_settings.AutoReconnect);
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.6) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };
        _networkDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _networkDebounceTimer.Tick += OnNetworkDebounceTick;
        SubscribeNetworkMonitors();
        Loaded += OnLoaded;
        if (!string.IsNullOrWhiteSpace(initialLink)) _ = HandleStartupLinkAsync(initialLink);
    }

    internal static StartupRegistration CreateStartupRegistration()
    {
        var process = Environment.ProcessPath;
        var executable = process is not null && Path.GetFileName(process).Equals("TsubasaDesk.exe", StringComparison.OrdinalIgnoreCase)
            ? process
            : Path.Combine(AppContext.BaseDirectory, "TsubasaDesk.exe");
        return new StartupRegistration(executable);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Keep custom chrome inside the working area on smaller displays.
        var area = SystemParameters.WorkArea;
        if (Height > area.Height - 8) Height = Math.Max(MinHeight, area.Height - 8);
        if (Width > area.Width - 8) Width = Math.Max(MinWidth, area.Width - 8);
        Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
        Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
        // The notification-area icon is available while visible, hidden, or minimized.
        _trayIcon.Visible = true;
        _vm.Log.Info($"系统托盘图标已启用：{_trayIcon.Visible}；图标 {_trayIconImage.Width}×{_trayIconImage.Height}，句柄 {_trayIconImage.Handle}。");
        UpdateTrayText();
        if (_startHidden)
        {
            Opacity = 1;
            if (_vm.SelectedProfile is not null)
            {
                HideToTray();
                _vm.Log.Info("开机自动连接：正在连接上次选择的节点并保持后台运行。");
                _ = _vm.ToggleConnectionAsync();
            }
            else
            {
                ShowInTaskbar = true;
                _vm.Log.Warn("已开启开机自动连接，但本机没有可用节点；主窗口保持显示。");
            }
        }
        await Task.CompletedTask;
    }

    private void SubscribeNetworkMonitors()
    {
        try
        {
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _powerEventsSubscribed = true;
            _vm.Log.Info("已启用网络变化与睡眠恢复监听，用于断线自动重连。");
        }
        catch (Exception ex)
        {
            _vm.Log.Warn($"无法启用网络或电源监听：{ex.Message}");
        }
    }

    private void UnsubscribeNetworkMonitors()
    {
        try
        {
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        }
        catch (Exception) { }
        if (!_powerEventsSubscribed) return;
        try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; }
        catch (Exception) { }
        _powerEventsSubscribed = false;
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable) QueueNetworkReconnect("网络连接已恢复");
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        try
        {
            if (NetworkInterface.GetIsNetworkAvailable()) QueueNetworkReconnect("网络地址发生变化");
        }
        catch (NetworkInformationException) { }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) QueueNetworkReconnect("系统已从睡眠或休眠恢复");
    }

    private void QueueNetworkReconnect(string reason)
    {
        if (_closeAfterShutdown || _isSessionEnding) return;
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closeAfterShutdown || _isSessionEnding) return;
                _networkReason = reason;
                _networkDebounceTimer.Stop();
                _networkDebounceTimer.Start();
            }));
        }
        catch (Exception) { /* The window is shutting down. */ }
    }

    private void OnNetworkDebounceTick(object? sender, EventArgs e)
    {
        _networkDebounceTimer.Stop();
        if (_closeAfterShutdown || _isSessionEnding) return;
        _vm.OnNetworkEnvironmentChanged(_networkReason);
    }

    private static Drawing.Icon CreateTrayIcon()
    {
        try
        {
            var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/logo.ico"));
            if (resource?.Stream is not null)
            {
                using var stream = resource.Stream;
                return new Drawing.Icon(stream, 32, 32);
            }
        }
        catch (Exception) { /* Fall back to the standard Windows icon if resources are unavailable. */ }
        return (Drawing.Icon)Drawing.SystemIcons.Application.Clone();
    }

    private void OnTrayMouseClick(object? sender, Forms.MouseEventArgs e)
    {
        if (e.Button == Forms.MouseButtons.Left) Dispatcher.BeginInvoke(new Action(RestoreFromTray));
    }

    private void OnTrayMenuOpening(object? sender, CancelEventArgs e) => RebuildTrayMenu();

    private void RebuildTrayMenu()
    {
        _trayMenu.Items.Clear();
        var selected = _vm.SelectedProfile;
        var status = _vm.IsEngineActive && selected is not null
            ? $"{_vm.StatusLabel} · {selected.Name}"
            : _vm.StatusLabel;
        _trayMenu.Items.Add(new Forms.ToolStripMenuItem(status) { Enabled = false });
        _trayMenu.Items.Add(new Forms.ToolStripSeparator());

        var toggleItem = new Forms.ToolStripMenuItem(_vm.IsEngineActive ? _vm.ConnectLabel : "连接节点");
        toggleItem.Enabled = _vm.IsEngineActive ? _vm.CanConnect : _vm.SelectedProfile is not null;
        toggleItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(async () => await _vm.ToggleConnectionAsync()));
        _trayMenu.Items.Add(toggleItem);

        if (_vm.Profiles.Count > 0)
        {
            _trayMenu.Items.Add(new Forms.ToolStripSeparator());
            _trayMenu.Items.Add(new Forms.ToolStripMenuItem("切换节点") { Enabled = false });
            foreach (var profile in _vm.Profiles.ToArray())
            {
                var item = new Forms.ToolStripMenuItem(profile.Name)
                {
                    Checked = selected is not null && selected.Id == profile.Id
                };
                var id = profile.Id;
                item.Click += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    var target = _vm.Profiles.FirstOrDefault(p => p.Id == id);
                    if (target is not null) _vm.SelectedProfile = target;
                }));
                _trayMenu.Items.Add(item);
            }
        }

        _trayMenu.Items.Add(new Forms.ToolStripSeparator());
        var showItem = new Forms.ToolStripMenuItem("显示主窗口")
        {
            Font = new Drawing.Font(_trayMenu.Font, Drawing.FontStyle.Bold)
        };
        showItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(RestoreFromTray));
        _trayMenu.Items.Add(showItem);
        var exitItem = new Forms.ToolStripMenuItem("退出 Tsubasa Desk");
        exitItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(ExitFromTray));
        _trayMenu.Items.Add(exitItem);
        UpdateTrayText();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName == nameof(MainViewModel.StatusLabel) ||
            e.PropertyName == nameof(MainViewModel.SelectedProfile))
            UpdateTrayText();
    }

    private void UpdateTrayText()
    {
        if (_trayIcon is null) return;
        var selected = _vm.SelectedProfile;
        var text = _vm.IsEngineActive && selected is not null
            ? $"Tsubasa Desk · {_vm.StatusLabel} · {selected.Name}{BuildTrayRateText()}"
            : $"Tsubasa Desk · {_vm.StatusLabel}";
        if (text.Length > 63) text = text[..62] + "…";
        if (text == _lastTrayText) return;
        try { _trayIcon.Text = text; _lastTrayText = text; }
        catch (Exception) { }
    }

    private string BuildTrayRateText()
    {
        var samples = _vm.Timeline.GetSamples();
        if (samples.Count < 2) return "";
        var last = samples[^1];
        var previous = samples[^2];
        var seconds = (last.Time - previous.Time).TotalSeconds;
        if (seconds <= 0.5 || seconds > 15) return "";
        var down = Math.Max(0, last.BytesDown - previous.BytesDown) / seconds;
        var up = Math.Max(0, last.BytesUp - previous.BytesUp) / seconds;
        return $" · ↓{FormatRate(down)} ↑{FormatRate(up)}";
    }

    private static string FormatRate(double bytesPerSecond)
    {
        if (bytesPerSecond < 1024) return $"{bytesPerSecond:0} B/s";
        if (bytesPerSecond < 1024 * 1024) return $"{bytesPerSecond / 1024:0.0} KB/s";
        return $"{bytesPerSecond / (1024 * 1024):0.0} MB/s";
    }

    private void HideToTray()
    {
        if (_closeAfterShutdown || _isSessionEnding) return;
        _trayIcon.Visible = true;
        Hide();
        ShowInTaskbar = false;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        _vm.Log.Info($"主窗口已隐藏到系统托盘；核心保持运行：{_vm.IsEngineActive}。");
    }

    private void RestoreFromTray()
    {
        if (_closeAfterShutdown || _isSessionEnding) return;
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Focus();
    }

    private void ExitFromTray()
    {
        if (_closeAfterShutdown || _isSessionEnding) return;
        _exitingFromTray = true;
        _trayIcon.Visible = false;
        Close();
    }

    private async Task HandleStartupLinkAsync(string link)
    {
        await Task.Yield();
        if (Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Host.Equals("import", StringComparison.OrdinalIgnoreCase))
        {
            var dialog = new ImportLinkWindow(link) { Owner = this };
            if (dialog.ShowDialog() == true && dialog.Profile is not null) _vm.Upsert(dialog.Profile);
        }
        else ShowToast("无法识别这条 tsubasa:// 链接，请检查链接是否完整。", true);
    }

    private void ImportLink_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ImportLinkWindow { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Profile is not null) _vm.Upsert(dialog.Profile);
    }

    private void AddManual_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new EditorWindow(null) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Profile is not null) _vm.Upsert(dialog.Profile);
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanModify || _vm.SelectedProfile is null) return;
        var dialog = new EditorWindow(_vm.SelectedProfile.Clone()) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Profile is not null) _vm.UpdateSelected(dialog.Profile);
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanModify || _vm.SelectedProfile is null) return;
        var dialog = new TextPromptWindow(
            "重命名节点",
            "给这个节点起一个容易辨认的名字。修改只影响本机显示，不会更改服务器配置。",
            _vm.SelectedProfile.Name,
            "保存名称",
            "例如：AWS KR、日本 · 东京",
            value => string.IsNullOrWhiteSpace(value) ? "节点名称不能为空。" : value.Trim().Length > 80 ? "节点名称不能超过 80 个字符。" : null) { Owner = this };
        if (dialog.ShowDialog() == true) _vm.RenameSelected(dialog.Value!);
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanModify || _vm.SelectedProfile is null) return;
        var name = _vm.SelectedProfile.Name;
        var dialog = new ConfirmWindow("移除这个节点？", $"「{name}」及其在本机加密保存的凭据将被删除。\n此操作只会影响 Tsubasa Desk，不会改动远端服务器。", "确认移除") { Owner = this };
        if (dialog.ShowDialog() == true) _vm.DeleteSelected();
    }

    private void CopyLink_Click(object sender, RoutedEventArgs e) => _vm.CopySelectedLink();

    private void Logs_Click(object sender, RoutedEventArgs e)
    {
        if (_logsWindow is not null)
        {
            if (_logsWindow.WindowState == WindowState.Minimized) _logsWindow.WindowState = WindowState.Normal;
            _logsWindow.Activate();
            return;
        }
        _logsWindow = new LogsWindow(_vm.Log) { Owner = this };
        _logsWindow.Closed += (_, _) => _logsWindow = null;
        _logsWindow.Show();
    }

    private void Diagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (_diagnosticsWindow is not null)
        {
            if (_diagnosticsWindow.WindowState == WindowState.Minimized) _diagnosticsWindow.WindowState = WindowState.Normal;
            _diagnosticsWindow.Activate();
            return;
        }
        _diagnosticsWindow = new DiagnosticsWindow(_vm, _settings) { Owner = this };
        _diagnosticsWindow.Closed += (_, _) => _diagnosticsWindow = null;
        _diagnosticsWindow.Show();
    }

    private void NodeTest_Click(object sender, RoutedEventArgs e)
    {
        if (_nodeTestWindow is not null)
        {
            if (_nodeTestWindow.WindowState == WindowState.Minimized) _nodeTestWindow.WindowState = WindowState.Normal;
            _nodeTestWindow.Activate();
            return;
        }
        _nodeTestWindow = new NodeTestWindow(_vm) { Owner = this };
        _nodeTestWindow.Closed += (_, _) => _nodeTestWindow = null;
        _nodeTestWindow.Show();
    }

    private void Subscriptions_Click(object sender, RoutedEventArgs e)
    {
        if (_subscriptionWindow is not null)
        {
            if (_subscriptionWindow.WindowState == WindowState.Minimized) _subscriptionWindow.WindowState = WindowState.Normal;
            _subscriptionWindow.Activate();
            return;
        }
        _subscriptionWindow = new SubscriptionWindow(_vm) { Owner = this };
        _subscriptionWindow.Closed += (_, _) => _subscriptionWindow = null;
        _subscriptionWindow.Show();
    }

    private void Routing_Click(object sender, RoutedEventArgs e)
    {
        if (_routingWindow is not null)
        {
            if (_routingWindow.WindowState == WindowState.Minimized) _routingWindow.WindowState = WindowState.Normal;
            _routingWindow.Activate();
            return;
        }
        _routingWindow = new RoutingWindow(_vm) { Owner = this };
        _routingWindow.Closed += (_, _) => _routingWindow = null;
        _routingWindow.Show();
    }

    private void History_Click(object sender, RoutedEventArgs e)
    {
        if (_historyWindow is not null)
        {
            if (_historyWindow.WindowState == WindowState.Minimized) _historyWindow.WindowState = WindowState.Normal;
            _historyWindow.Activate();
            return;
        }
        _historyWindow = new HistoryWindow(_vm) { Owner = this };
        _historyWindow.Closed += (_, _) => _historyWindow = null;
        _historyWindow.Show();
    }

    private void Telemetry_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedProfile is not null) _vm.IsTelemetryViewActive = true;
    }

    private void Telemetry_BackRequested(object? sender, EventArgs e) => _vm.IsTelemetryViewActive = false;

    private void BackupNode_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedProfile is null) return;
        var dialog = new BackupNodeWindow(_vm) { Owner = this };
        dialog.ShowDialog();
    }

    private async void ToggleConnection_Click(object sender, RoutedEventArgs e) => await _vm.ToggleConnectionAsync();

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsWindow is not null)
        {
            if (_settingsWindow.WindowState == WindowState.Minimized) _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow(_settingsStore, _startup, _settings, _vm) { Owner = this };
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.ShowDialog();
    }

    private void ShowToast(string message, bool isError)
    {
        _lastToastError = isError;
        ToastText.Text = message;
        ApplyToastBrushes();
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
        if (!IsVisible && _trayIcon.Visible)
        {
            try
            {
                _trayIcon.ShowBalloonTip(3200, "Tsubasa Desk", message,
                    isError ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
            }
            catch (Exception) { }
        }
    }

    private void ApplyToastBrushes()
    {
        ToastDot.Fill = ThemeManager.Brush(_lastToastError ? "ToastErrorBrush" : "ToastSuccessBrush", _lastToastError ? "#FB7185" : "#45E0C0");
        Toast.BorderBrush = ThemeManager.Brush(_lastToastError ? "ToastErrorBorderBrush" : "ToastBorderBrush", _lastToastError ? "#7D4054" : "#44678B");
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (Toast.Visibility == Visibility.Visible) ApplyToastBrushes();
    }

    private void OnSessionEnding(object? sender, SessionEndingCancelEventArgs e) => _isSessionEnding = true;

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2) { ToggleMaximize(); return; }
        try { DragMove(); } catch (InvalidOperationException) { }
    }

    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Minimize_Click(object sender, RoutedEventArgs e) => HideToTray();
    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded && RootBorder is null) return;
        if (WindowState == WindowState.Minimized && _trayIcon is not null && !_closeAfterShutdown && !_isSessionEnding)
        {
            HideToTray();
            return;
        }
        if (WindowState == WindowState.Maximized)
        {
            RootBorder.Margin = new Thickness(0);
            RootBorder.CornerRadius = new CornerRadius(0);
            RootBorder.BorderThickness = new Thickness(0);
            MaximizeGlyph.Text = "\uE923";
        }
        else
        {
            RootBorder.Margin = new Thickness(0);
            RootBorder.CornerRadius = new CornerRadius(0);
            RootBorder.BorderThickness = new Thickness(0);
            MaximizeGlyph.Text = "\uE922";
        }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_closeAfterShutdown) { base.OnClosing(e); return; }
        if (_settings.CloseAction == CloseWindowAction.Minimize && !_isSessionEnding && !_exitingFromTray)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }
        if (!_vm.IsEngineActive) { base.OnClosing(e); return; }
        e.Cancel = true;
        _closeAfterShutdown = true;
        IsEnabled = false;
        try { await _vm.DisposeAsync(); }
        finally { Close(); }
    }

    protected override void OnClosed(EventArgs e)
    {
        _toastTimer.Stop();
        _networkDebounceTimer.Stop();
        UnsubscribeNetworkMonitors();
        _vm.Notice -= ShowToast;
        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        ThemeManager.ThemeChanged -= OnThemeChanged;
        if (Application.Current is not null) Application.Current.SessionEnding -= OnSessionEnding;
        _vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _trayIcon.MouseClick -= OnTrayMouseClick;
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _trayMenu.Opening -= OnTrayMenuOpening;
        _trayMenu.Dispose();
        _trayIconImage.Dispose();
        base.OnClosed(e);
    }
}
