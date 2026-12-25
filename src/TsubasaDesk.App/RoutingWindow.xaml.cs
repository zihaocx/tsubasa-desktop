using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using TsubasaDesk.App.ViewModels;
using TsubasaDesk.Core.Routing;

namespace TsubasaDesk.App;

public partial class RoutingWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _statsTimer;
    private bool _ready;
    private bool _closed;

    public RoutingWindow(MainViewModel vm)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        InitializeComponent();
        _statsTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _statsTimer.Tick += (_, _) => RefreshStats();
        Loaded += (_, _) =>
        {
            LoadCurrent();
            _statsTimer.Start();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _statsTimer.Stop();
        };
    }

    private void LoadCurrent()
    {
        _ready = false;
        var profile = _vm.SelectedProfile;
        NodeModeHeading.Text = profile is null ? "未选择节点" : $"当前节点「{profile.Name}」分流模式";
        var canChangeMode = _vm.CanModify;
        ModeHintText.Text = canChangeMode
            ? "模式随节点保存在本机，连接时生效；自定义规则作为补充叠加在规则分流中。"
            : "当前连接正在使用启动时的分流模式与规则快照；断开连接后可修改模式，规则下次连接生效。";
        RuleModeOption.IsEnabled = GlobalModeOption.IsEnabled = DirectModeOption.IsEnabled = canChangeMode;
        switch (_vm.SelectedRoutingMode)
        {
            case ProfileRoutingMode.Global: GlobalModeOption.IsChecked = true; break;
            case ProfileRoutingMode.Direct: DirectModeOption.IsChecked = true; break;
            default: RuleModeOption.IsChecked = true; break;
        }
        RulesInput.Text = _vm.RoutingRules.ToText();
        _ready = true;
        RuleCountText.Text = $"已加载 {_vm.RoutingRules.Rules.Count} 条规则";
        RefreshStats();
    }

    private void RefreshStats()
    {
        if (_closed) return;
        var hits = _vm.RuleHitCounts;
        var stats = _vm.RoutingStats;
        var lines = new List<string>();
        if (_vm.RoutingRules.Rules.Count == 0)
            lines.Add("（暂无自定义规则）");
        foreach (var rule in _vm.RoutingRules.Rules)
            lines.Add($"{hits.GetValueOrDefault("custom:" + rule.Id)} 次 · {rule.Display}");
        lines.Add($"内置直连 {hits.GetValueOrDefault("builtin:direct")} 次 · 内置代理/默认 {hits.GetValueOrDefault("builtin:proxy")} 次 · 全部直连 {hits.GetValueOrDefault("mode:direct")} 次 · 全局 {hits.GetValueOrDefault("mode:global")} 次");
        if (stats is null)
            lines.Add("当前没有活动连接：连接后显示实时命中统计。");
        else
            lines.Add($"本会话流量：直连 {stats.DirectConnections} · 隧道 {stats.ProxiedConnections} · 失败 {stats.FailedConnections} · 活动 {stats.ActiveConnections}");
        HitStatsText.Text = string.Join(Environment.NewLine, lines);
    }

    private void ModeOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not FrameworkElement { Tag: string tag }) return;
        if (!_vm.CanModify) return;
        var mode = tag switch
        {
            nameof(ProfileRoutingMode.Global) => ProfileRoutingMode.Global,
            nameof(ProfileRoutingMode.Direct) => ProfileRoutingMode.Direct,
            _ => ProfileRoutingMode.Rule
        };
        if (_vm.SelectedRoutingMode == mode) return;
        _vm.SelectedRoutingMode = mode;
        StatusText.Text = $"已将该节点分流模式设为「{_vm.SelectedRoutingModeText}」。";
        RefreshStats();
    }

    private void SaveRules_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SaveRoutingRules(RulesInput.Text ?? "", out var errors))
        {
            RuleCountText.Text = $"已保存 {_vm.RoutingRules.Rules.Count} 条规则";
            StatusText.Text = _vm.IsEngineActive
                ? "规则已保存；当前连接仍使用启动时的规则快照，重新连接后生效。"
                : "自定义规则已保存，下次连接生效。";
            RefreshStats();
        }
        else
        {
            StatusText.Text = "规则未保存：" + string.Join("；", errors.Take(2));
        }
    }

    private void SaveAndClose_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.SaveRoutingRules(RulesInput.Text ?? "", out var errors))
        {
            StatusText.Text = "规则未保存：" + string.Join("；", errors.Take(2));
            return;
        }
        Close();
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "导入自定义分流规则",
            Filter = "规则文本 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var text = File.ReadAllText(dialog.FileName, Encoding.UTF8);
            if (text.Length > 256 * 1024)
            {
                StatusText.Text = "导入失败：规则文件超过 256 KB 上限。";
                return;
            }
            RulesInput.Text = text;
            RuleCountText.Text = "已载入文件内容，点击「保存规则」后生效";
            StatusText.Text = $"已从 {Path.GetFileName(dialog.FileName)} 载入规则文本。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = "导入失败：" + ex.Message;
        }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出自定义分流规则",
            FileName = "tsubasa-routing-rules.txt",
            Filter = "规则文本 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            DefaultExt = ".txt",
            AddExtension = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, RulesInput.Text ?? "", new UTF8Encoding(false));
            StatusText.Text = $"规则文本已导出到 {dialog.FileName}（不包含节点凭据）。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = "导出失败：" + ex.Message;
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
