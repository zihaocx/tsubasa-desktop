using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using TsubasaDesk.App.Views;
using TsubasaDesk.App.ViewModels;
using TsubasaDesk.Core.Models;

namespace TsubasaDesk.App;

public partial class NodeTestWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly ObservableCollection<NodeTestRow> _rows = [];
    private CancellationTokenSource? _cts;
    private bool _busy;
    private bool _closed;

    public NodeTestWindow(MainViewModel vm)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        InitializeComponent();
        ResultsList.ItemsSource = _rows;
        foreach (var profile in _vm.Profiles)
            _rows.Add(new NodeTestRow(profile.Clone()));
        var hasRows = _rows.Count > 0;
        ResultsList.Visibility = hasRows ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Visibility = hasRows ? Visibility.Collapsed : Visibility.Visible;
        StartButton.IsEnabled = hasRows;
        Closed += (_, _) =>
        {
            _closed = true;
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        };
    }

    private async void Start_Click(object sender, RoutedEventArgs e) => await RunAsync();

    private async Task RunAsync()
    {
        if (_busy || _closed || _rows.Count == 0) return;
        if (_vm.IsEngineActive)
        {
            var confirm = new ConfirmWindow("检测期间保持当前连接？",
                "当前节点正在连接中。继续检测会临时启动额外的核心进程，部分单客户端服务端可能把当前连接视为重复客户端。\n检测不会修改系统代理，也不会断开当前连接；也可以先停止并稍后再测。",
                "仍然检测") { Owner = this };
            if (confirm.ShowDialog() != true) return;
        }
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _busy = true;
        StartButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        foreach (var row in _rows) row.Reset();
        var index = 0;
        var passed = 0;
        var failed = 0;
        try
        {
            foreach (var row in _rows)
            {
                if (token.IsCancellationRequested || _closed) break;
                index++;
                row.StatusText = "正在连接并握手…";
                row.ResultText = "检测中";
                SummaryText.Text = $"正在检测 {index}/{_rows.Count}：{row.Name}…";
                StatusText.Text = "检测过程中可随时点击「停止」；临时核心会被清理。";
                try
                {
                    var result = await _vm.NodeTests.TestOneAsync(row.Profile, token);
                    if (_closed) return;
                    row.Apply(result);
                    if (result.Success) passed++; else failed++;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    row.StatusText = "已取消检测";
                    row.ResultText = "已取消";
                    break;
                }
                catch (Exception ex)
                {
                    row.StatusText = ex.Message;
                    row.ResultText = "失败";
                    failed++;
                }
            }
        }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                StartButton.IsEnabled = _rows.Count > 0;
                StopButton.IsEnabled = false;
                var completed = _rows.Count(r => r.ResultText is not ("等待检测" or "检测中"));
                SummaryText.Text = token.IsCancellationRequested
                    ? $"检测已停止：已完成 {completed}/{_rows.Count} 个节点。"
                    : $"检测完成：{_rows.Count} 个节点，可用 {passed} 个，失败 {failed} 个。";
                StatusText.Text = "测速结果为当前时刻的临时连接数据，不代表节点长期稳定性。";
            }
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy) return;
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        StatusText.Text = "正在停止检测并清理临时核心…";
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

    private sealed class NodeTestRow : INotifyPropertyChanged
    {
        private string _status = "等待检测";
        private string _latency = "—";
        private string _loss = "—";
        private string _exitIp = "—";
        private string _elapsed = "—";
        private string _result = "等待检测";

        public TunnelProfile Profile { get; }
        public string Name => Profile.Name;
        public string StatusText { get => _status; set { _status = value; OnChanged(); } }
        public string LatencyText { get => _latency; private set { _latency = value; OnChanged(); } }
        public string LossText { get => _loss; private set { _loss = value; OnChanged(); } }
        public string ExitIpText { get => _exitIp; private set { _exitIp = value; OnChanged(); } }
        public string ElapsedText { get => _elapsed; private set { _elapsed = value; OnChanged(); } }
        public string ResultText { get => _result; set { _result = value; OnChanged(); } }

        public NodeTestRow(TunnelProfile profile) => Profile = profile;

        public event PropertyChangedEventHandler? PropertyChanged;

        public void Reset()
        {
            StatusText = "等待检测";
            LatencyText = "—";
            LossText = "—";
            ExitIpText = "—";
            ElapsedText = "—";
            ResultText = "等待检测";
        }

        public void Apply(Core.Diagnostics.NodeTestResult result)
        {
            LatencyText = result.Success && result.LatencyMs > 0 ? $"{result.LatencyMs:0} ms" : "—";
            LossText = result.Success ? $"{result.LossPercent:0.0}%" : "—";
            ExitIpText = string.IsNullOrWhiteSpace(result.ExitIp) ? "—" : result.ExitIp;
            ElapsedText = $"{result.Elapsed.TotalSeconds:0.0} s";
            ResultText = result.Success ? "可用" : "失败";
            StatusText = result.Message;
        }

        private void OnChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
