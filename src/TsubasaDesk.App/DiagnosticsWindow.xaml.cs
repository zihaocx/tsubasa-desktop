using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using TsubasaDesk.App.ViewModels;
using TsubasaDesk.Core.Settings;

namespace TsubasaDesk.App;

public partial class DiagnosticsWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly AppSettings _settings;
    private string _report = "";
    private string? _lastSavedPath;
    private bool _busy;
    private bool _closed;

    public DiagnosticsWindow(MainViewModel vm, AppSettings settings)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        InitializeComponent();
        Loaded += async (_, _) => await RunAsync();
        Closed += (_, _) => _closed = true;
    }

    private async Task RunAsync()
    {
        if (_busy || _closed) return;
        _busy = true;
        RefreshButton.IsEnabled = false;
        CopyButton.IsEnabled = false;
        SaveAsButton.IsEnabled = false;
        StatusText.Text = "正在检查连接、代理与运行环境…";
        ReportText.Text = "正在生成脱敏诊断报告，请稍候…";
        try
        {
            var result = await _vm.RunDiagnosticsAsync(_settings);
            if (_closed) return;
            _report = result.Report;
            _lastSavedPath = result.FilePath;
            ReportText.Text = _report;
            PathText.Text = _lastSavedPath;
            PathText.ToolTip = _lastSavedPath;
            StatusText.Text = $"诊断完成 · {DateTime.Now:HH:mm:ss} · 报告已脱敏并自动保存到本机";
            CopyButton.IsEnabled = true;
            SaveAsButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            if (_closed) return;
            _vm.Log.Error($"生成诊断报告失败：{ex.Message}");
            StatusText.Text = "诊断失败：" + ex.Message;
            ReportText.Text = "无法生成诊断报告。请查看运行日志后重试。";
        }
        finally
        {
            _busy = false;
            if (!_closed) RefreshButton.IsEnabled = true;
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RunAsync();

    private async void Repair_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed) return;
        _busy = true;
        RepairButton.IsEnabled = false;
        RefreshButton.IsEnabled = false;
        CopyButton.IsEnabled = false;
        SaveAsButton.IsEnabled = false;
        StatusText.Text = "正在执行一键修复并重新检查…";
        try
        {
            var summary = await _vm.RunRepairAsync();
            if (_closed) return;
            _busy = false;
            await RunAsync();
            if (_closed) return;
            if (!string.IsNullOrEmpty(_report) && !string.IsNullOrEmpty(_lastSavedPath))
            {
                try { File.AppendAllText(_lastSavedPath, Environment.NewLine + Environment.NewLine + summary + Environment.NewLine, new UTF8Encoding(false)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            ReportText.Text = _report + Environment.NewLine + Environment.NewLine + summary;
            StatusText.Text = $"一键修复已执行并重新诊断 · {DateTime.Now:HH:mm:ss}";
            CopyButton.IsEnabled = true;
            SaveAsButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            if (_closed) return;
            _vm.Log.Error($"一键修复失败：{ex.Message}");
            StatusText.Text = "一键修复失败：" + ex.Message;
        }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                RepairButton.IsEnabled = true;
                RefreshButton.IsEnabled = true;
            }
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_report)) return;
        try
        {
            Clipboard.SetText(_report);
            StatusText.Text = "已复制脱敏后的诊断报告，可直接粘贴到反馈中。";
        }
        catch (Exception)
        {
            StatusText.Text = "暂时无法访问剪贴板，请稍后重试或使用「另存为」。";
        }
    }

    private void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_report)) return;
        var dialog = new SaveFileDialog
        {
            Title = "保存脱敏诊断报告",
            FileName = $"TsubasaDesk-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
            Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            DefaultExt = ".txt",
            AddExtension = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, _report, new UTF8Encoding(false));
            _lastSavedPath = dialog.FileName;
            PathText.Text = dialog.FileName;
            PathText.ToolTip = dialog.FileName;
            StatusText.Text = "已另存脱敏诊断报告。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "保存失败：" + ex.Message;
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = Path.Combine(_vm.DataDirectory, "diagnostics");
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{directory}\"") { UseShellExecute = true });
        }
        catch (Exception)
        {
            StatusText.Text = "无法打开诊断目录，请手动检查数据目录下的 diagnostics 文件夹。";
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) try { DragMove(); } catch (InvalidOperationException) { }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
