using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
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
    private readonly Forms.ContextMenuStrip _trayMenu;
    private readonly Forms.NotifyIcon _trayIcon;
    private readonly Drawing.Icon _trayIconImage;
    private bool _exitingFromTray;

    public MainWindow(string? initialLink = null) : this(initialLink, new SettingsStore(), null) { }

    internal MainWindow(string? initialLink, SettingsStore settingsStore, AppSettings? loadedSettings)
    {
        InitializeComponent();
        _settingsStore = settingsStore;
        _settings = loadedSettings ?? _settingsStore.Load();
        if (ThemeManager.Current != _settings.Theme) ThemeManager.Apply(_settings.Theme);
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
            ShowCheckMargin = false
        };
        var showItem = new Forms.ToolStripMenuItem("显示主窗口")
        {
            Font = new Drawing.Font(_trayMenu.Font, Drawing.FontStyle.Bold)
        };
        showItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(RestoreFromTray));
        var exitItem = new Forms.ToolStripMenuItem("退出 Tsubasa Desk");
        exitItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(ExitFromTray));
        _trayMenu.Items.Add(showItem);
        _trayMenu.Items.Add(new Forms.ToolStripSeparator());
        _trayMenu.Items.Add(exitItem);
        _trayIconImage = CreateTrayIcon();
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _trayIconImage,
            Text = "Tsubasa Desk · 右键可退出",
            ContextMenuStrip = _trayMenu,
            Visible = false
        };
        _trayIcon.MouseClick += OnTrayMouseClick;
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.6) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };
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
        await Task.CompletedTask;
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
        ThemeManager.ThemeChanged -= OnThemeChanged;
        if (Application.Current is not null) Application.Current.SessionEnding -= OnSessionEnding;
        _vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _trayIcon.MouseClick -= OnTrayMouseClick;
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _trayMenu.Dispose();
        _trayIconImage.Dispose();
        base.OnClosed(e);
    }
}
