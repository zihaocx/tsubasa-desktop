using System.IO;
using System.Windows;
using System.Windows.Input;
using TsubasaDesk.App.Views;
using TsubasaDesk.App.ViewModels;
using TsubasaDesk.Core.Updates;

namespace TsubasaDesk.App;

public partial class AppUpdateWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly AppUpdateService _updates;
    private CancellationTokenSource? _operation;
    private AppUpdateCheck? _available;
    private AppUpdatePackage? _prepared;
    private AppUpdateBackup? _backup;
    private bool _busy;
    private bool _closed;

    public AppUpdateWindow(MainViewModel vm)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _updates = vm.AppUpdates;
        InitializeComponent();
        Loaded += (_, _) => RefreshPage();
        Closed += AppUpdateWindow_Closed;
    }

    private void RefreshPage()
    {
        InstalledAppText.Text = $"当前版本 v{_updates.CurrentVersionText}";
        _backup = _updates.GetPreviousBackup();
        RollbackPanel.Visibility = _backup is null ? Visibility.Collapsed : Visibility.Visible;
        if (_backup is not null)
            RollbackTitle.Text = $"上一版本 v{_backup.Version} 已备份，可回滚";
    }

    private void AppUpdateWindow_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        try { _operation?.Cancel(); } catch (ObjectDisposedException) { }
        _operation?.Dispose();
        _operation = null;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        CheckButton.IsEnabled = !busy;
        CheckButton.Content = busy ? "请稍候…" : "检查更新";
        ActionButton.IsEnabled = !busy;
        RollbackButton.IsEnabled = !busy && _backup is not null;
    }

    private CancellationTokenSource BeginOperation()
    {
        try { _operation?.Cancel(); } catch (ObjectDisposedException) { }
        _operation?.Dispose();
        _operation = new CancellationTokenSource();
        return _operation;
    }

    private static string DescribeError(Exception ex) =>
        ex is AppUpdateException or IOException or UnauthorizedAccessException
            ? ex.Message
            : "无法连接官方更新服务：" + ex.Message;

    private void ShowPanel(string title, string detail, bool error = false)
    {
        UpdatePanel.Visibility = Visibility.Visible;
        UpdateTitle.Text = title;
        UpdateTitle.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, error ? "ErrorTextBrush" : "TextBrush");
        UpdateDetail.Text = detail;
    }

    private async void Check_Click(object sender, RoutedEventArgs e) => await CheckAsync();

    private async Task CheckAsync()
    {
        if (_busy || _closed) return;
        var operation = BeginOperation();
        var token = operation.Token;
        _available = null;
        _prepared = null;
        SetBusy(true);
        NotesPanel.Visibility = Visibility.Collapsed;
        NotesText.Text = "";
        UpdateProgress.Visibility = Visibility.Collapsed;
        ActionButton.Visibility = Visibility.Collapsed;
        StatusText.Text = "正在查询官方 GitHub Release…";
        ShowPanel("正在检查桌面程序更新…", "只查询 zihaocx/tsubasa-desktop 的正式稳定版，不会修改任何本地文件。");
        try
        {
            var check = await _updates.CheckForUpdateAsync(token);
            if (_closed || token.IsCancellationRequested) return;
            _available = check;
            if (check.HasUpdate && check.Update is { } release)
            {
                var published = release.PublishedAt?.ToLocalTime().ToString("yyyy-MM-dd") ?? "日期未知";
                var size = release.ArchiveSizeBytes / (1024d * 1024d);
                ShowPanel($"发现新版本 v{release.Version}",
                    $"当前 v{_updates.CurrentVersionText} → 最新 v{release.Version} · 发布于 {published} · 安装包约 {size:0.0} MB。{Environment.NewLine}可先下载并校验；安装前不会改动当前程序。");
                if (!string.IsNullOrWhiteSpace(release.Notes))
                {
                    NotesPanel.Visibility = Visibility.Visible;
                    NotesText.Text = release.Notes;
                }
                ActionButton.Content = "下载并校验";
                ActionButton.Visibility = Visibility.Visible;
                StatusText.Text = "发现新版本，可下载并校验更新包。";
            }
            else
            {
                ShowPanel("桌面程序已是最新版本", $"当前 v{_updates.CurrentVersionText} 已是官方最新稳定版，不需要更新。");
                StatusText.Text = "桌面程序已是最新版本。";
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_closed) return;
            _vm.Log.Error($"检查桌面程序更新失败：{ex.Message}");
            ShowPanel("检查更新失败", DescribeError(ex) + Environment.NewLine + "当前程序未做任何更改。", true);
            StatusText.Text = "无法检查更新，当前程序未更改。";
        }
        finally { if (!_closed) SetBusy(false); }
    }

    private async void Action_Click(object sender, RoutedEventArgs e) => await RunActionAsync();

    private async Task RunActionAsync()
    {
        if (_busy || _closed) return;
        if (_prepared is not null)
        {
            await InstallPreparedAsync(_prepared);
            return;
        }
        if (_available is { HasUpdate: true } check) await DownloadAsync(check);
    }

    private async Task DownloadAsync(AppUpdateCheck check)
    {
        var operation = BeginOperation();
        var token = operation.Token;
        SetBusy(true);
        ActionButton.Visibility = Visibility.Collapsed;
        UpdateProgress.Value = 0;
        UpdateProgress.Visibility = Visibility.Visible;
        ShowPanel($"正在下载 v{check.LatestVersion.ToString(3)}…", "正在从官方 Release 下载 ZIP，核对大小、SHA-256、压缩包内路径与程序版本；尚未修改当前程序。");
        StatusText.Text = "正在下载并校验桌面程序更新…";
        var progress = new Progress<double>(value =>
        {
            if (!_closed && _busy) UpdateProgress.Value = Math.Clamp(value * 100d, 0, 100);
        });
        try
        {
            var package = await _updates.PrepareAsync(check, progress, token);
            if (_closed || token.IsCancellationRequested) return;
            _prepared = package;
            UpdateProgress.Value = 100;
            var active = _vm.IsEngineActive;
            ShowPanel($"v{package.Version.ToString(3)} 已下载并通过校验",
                $"程序版本与包内一致，SHA-256 校验通过，已暂存。{(active ? "当前正在连接；点击「安装并重启」后会先安全断开并恢复系统代理。" : "点击「安装并重启」后由助手替换文件并自动启动新版本。")}");
            ActionButton.Content = "安装并重启";
            ActionButton.Visibility = Visibility.Visible;
            StatusText.Text = "更新已就绪，安装前不会改动当前程序。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!_closed)
            {
                UpdateProgress.Visibility = Visibility.Collapsed;
                ActionButton.Content = "重试下载";
                ActionButton.Visibility = Visibility.Visible;
                ShowPanel("已取消下载", "当前桌面程序未更改，没有安装任何文件。");
                StatusText.Text = "已取消下载。";
            }
        }
        catch (Exception ex)
        {
            if (_closed) return;
            _vm.Log.Error($"下载桌面程序更新失败：{ex.Message}");
            UpdateProgress.Visibility = Visibility.Collapsed;
            ActionButton.Content = "重试下载";
            ActionButton.Visibility = Visibility.Visible;
            ShowPanel("下载或校验失败", DescribeError(ex) + Environment.NewLine + "当前桌面程序未更改。", true);
            StatusText.Text = "下载或校验失败，当前程序未更改。";
        }
        finally { if (!_closed) SetBusy(false); }
    }

    private async Task InstallPreparedAsync(AppUpdatePackage package)
    {
        var active = _vm.IsEngineActive;
        var confirm = new ConfirmWindow(
            active ? "断开连接并安装更新？" : $"安装桌面程序 v{package.Version.ToString(3)}？",
            active
                ? $"安装 v{package.Version.ToString(3)} 需要关闭当前程序并重启，当前连接会安全断开、Windows 系统代理会恢复。\n节点、凭据、设置和更新后的核心均会保留；旧程序文件会备份，复制失败会自动回滚。"
                : $"将关闭当前程序并重启到 v{package.Version.ToString(3)}；节点、凭据、设置和核心版本选择保持不变。\n旧程序文件会备份，复制失败会自动回滚。",
            "安装并重启",
            "更新不会改动节点、凭据或设置；文件替换失败会自动回滚旧版本。") { Owner = this };
        if (confirm.ShowDialog() != true) return;
        try
        {
            SetBusy(true);
            ActionButton.Visibility = Visibility.Collapsed;
            UpdateProgress.Visibility = Visibility.Collapsed;
            ShowPanel("正在准备重启更新…", "启动无界面更新助手；断开连接并恢复代理后程序会退出，由助手替换文件并重新打开。");
            StatusText.Text = "正在启动更新助手…";
            await Task.Yield();
            _ = _updates.StartUpdater(package);
            _vm.Log.Info($"桌面程序更新助手已启动：将安装 v{package.Version.ToString(3)} 并重启。");
            await _vm.DisposeAsync();
            Application.Current.Shutdown(0);
        }
        catch (Exception ex)
        {
            if (_closed) return;
            _vm.Log.Error($"无法启动桌面程序更新：{ex.Message}");
            ShowPanel("无法安装更新", DescribeError(ex) + Environment.NewLine + "当前程序未退出、文件未更改。", true);
            StatusText.Text = "安装未开始，当前程序未更改。";
            ActionButton.Content = "安装并重启";
            ActionButton.Visibility = Visibility.Visible;
            SetBusy(false);
        }
    }

    private async void Rollback_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed || _backup is null) return;
        var backup = _backup;
        var active = _vm.IsEngineActive;
        var confirm = new ConfirmWindow(
            active ? "回滚桌面程序并断开连接？" : $"回滚到 v{backup.Version}？",
            (active ? "回滚会关闭当前程序并重启，当前连接会安全断开并恢复系统代理。\n" : "") +
            $"将恢复备份中的桌面程序文件到 v{backup.Version}，并重新打开。节点、凭据与设置不会改动；当前版本会先保留一份副本。",
            "回滚并重启",
            "回滚不会改动节点、凭据或设置；当前版本会保留一份副本。") { Owner = this };
        if (confirm.ShowDialog() != true) return;
        try
        {
            SetBusy(true);
            StatusText.Text = "正在准备回滚助手…";
            _ = _updates.StartRollback(backup);
            _vm.Log.Info($"桌面程序回滚助手已启动：将恢复 v{backup.Version} 并重启。");
            await _vm.DisposeAsync();
            Application.Current.Shutdown(0);
        }
        catch (Exception ex)
        {
            if (_closed) return;
            _vm.Log.Error($"无法启动桌面程序回滚：{ex.Message}");
            ShowPanel("无法回滚", DescribeError(ex) + Environment.NewLine + "当前程序未退出、文件未更改。", true);
            StatusText.Text = "回滚未开始，当前程序未更改。";
            SetBusy(false);
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
