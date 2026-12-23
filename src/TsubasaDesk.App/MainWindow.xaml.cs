using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TsubasaDesk.App.ViewModels;
using TsubasaDesk.App.Views;

namespace TsubasaDesk.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _toastTimer;
    private bool _closeAfterShutdown;
    private LogsWindow? _logsWindow;

    public MainWindow(string? initialLink = null)
    {
        InitializeComponent();
        try { _vm = new MainViewModel(); }
        catch (Exception ex)
        {
            MessageBox.Show("无法打开本机节点库。\r\n\r\n" + ex.Message, "Tsubasa Desk", MessageBoxButton.OK, MessageBoxImage.Error);
            Application.Current.Shutdown(1);
            throw;
        }
        DataContext = _vm;
        _vm.Notice += ShowToast;
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.6) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };
        Loaded += OnLoaded;
        if (!string.IsNullOrWhiteSpace(initialLink)) _ = HandleStartupLinkAsync(initialLink);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Keep custom chrome inside the working area on smaller displays.
        var area = SystemParameters.WorkArea;
        if (Height > area.Height - 8) Height = Math.Max(MinHeight, area.Height - 8);
        if (Width > area.Width - 8) Width = Math.Max(MinWidth, area.Width - 8);
        Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
        Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
        await Task.CompletedTask;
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

    private void ShowToast(string message, bool isError)
    {
        ToastText.Text = message;
        ToastDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isError ? "#FB7185" : "#45E0C0"));
        Toast.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isError ? "#7D4054" : "#44678B"));
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2) { ToggleMaximize(); return; }
        try { DragMove(); } catch (InvalidOperationException) { }
    }

    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded && RootBorder is null) return;
        if (WindowState == WindowState.Maximized)
        {
            RootBorder.Margin = new Thickness(0);
            RootBorder.CornerRadius = new CornerRadius(0);
            MaximizeGlyph.Text = "\uE923";
        }
        else
        {
            RootBorder.Margin = new Thickness(14);
            RootBorder.CornerRadius = new CornerRadius(22);
            MaximizeGlyph.Text = "\uE922";
        }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_closeAfterShutdown) { base.OnClosing(e); return; }
        if (!_vm.IsEngineActive) { base.OnClosing(e); return; }
        e.Cancel = true;
        _closeAfterShutdown = true;
        IsEnabled = false;
        try { await _vm.DisposeAsync(); }
        finally { Close(); }
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.OnClosed(e);
    }
}
