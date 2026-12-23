using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using TsubasaDesk.Core.Diagnostics;

namespace TsubasaDesk.App;

public partial class LogsWindow : Window
{
    private readonly AppLog _log;
    private readonly DispatcherTimer _refreshTimer;
    private bool _dirty;

    public LogsWindow(AppLog log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        InitializeComponent();
        PathText.Text = _log.FilePath;
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(450) };
        _refreshTimer.Tick += (_, _) =>
        {
            if (!_dirty) return;
            _dirty = false;
            Reload();
        };
        _log.Changed += OnLogChanged;
        Loaded += (_, _) => { Reload(); _refreshTimer.Start(); };
        Closed += (_, _) => { _refreshTimer.Stop(); _log.Changed -= OnLogChanged; };
    }

    private void OnLogChanged()
    {
        if (Dispatcher.CheckAccess()) _dirty = true;
        else Dispatcher.BeginInvoke(() => _dirty = true);
    }

    private void Reload()
    {
        var atBottom = LogText.ExtentHeight <= LogText.ViewportHeight || LogText.VerticalOffset + LogText.ViewportHeight >= LogText.ExtentHeight - 6;
        var tail = _log.ReadTail();
        LogText.Text = string.IsNullOrEmpty(tail) ? "暂无运行日志。连接节点或修改设置后，诊断记录会自动出现在这里。" : tail;
        if (atBottom) LogText.ScrollToEnd();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        Reload();
        LogStatusText.Text = $"已刷新 · {DateTime.Now:HH:mm:ss} · 日志仅保存在本机";
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = _log.ReadTail();
            Clipboard.SetText(string.IsNullOrWhiteSpace(text) ? "（暂无运行日志）" : text);
            LogStatusText.Text = "已复制全部日志到剪贴板。";
        }
        catch (Exception)
        {
            LogStatusText.Text = "暂时无法访问剪贴板，请稍后重试。";
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_log.DirectoryPath);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_log.DirectoryPath}\"") { UseShellExecute = true });
        }
        catch (Exception)
        {
            LogStatusText.Text = "无法打开日志目录，请手动前往上方显示的路径。";
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) try { DragMove(); } catch (InvalidOperationException) { }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
