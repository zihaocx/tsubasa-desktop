using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TsubasaDesk.App.ViewModels;
using TsubasaDesk.Core.Diagnostics;

namespace TsubasaDesk.App;

public partial class HistoryWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _timer;
    private bool _closed;

    public HistoryWindow(MainViewModel vm)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        InitializeComponent();
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Redraw();
        Loaded += (_, _) =>
        {
            Redraw();
            _timer.Start();
        };
        SizeChanged += (_, _) => Redraw();
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
        };
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Redraw();

    private void Redraw()
    {
        if (_closed) return;
        var samples = _vm.Timeline.GetSamples();
        var events = _vm.Timeline.GetEvents();
        EventsList.ItemsSource = events.Count == 0
            ? new[] { "暂无链路事件。连接、自动重连、故障切换、网络变化或一键修复后会出现在这里。" }
            : events.Reverse().Select(e => $"{e.Time.ToLocalTime():HH:mm:ss}  [{e.Kind}]  {e.Message}").ToArray();
        if (samples.Count == 0)
        {
            SummaryText.Text = "当前会话尚无链路样本。连接并完成握手后，每 2 秒记录一次延迟、丢包与累计流量。";
            RangeText.Text = "样本只保存在本次程序运行的内存中；断开连接后仍可回看直到程序退出。";
            RttRangeText.Text = "";
            LossRangeText.Text = "";
            DrawEmpty(RttCanvas);
            DrawEmpty(LossCanvas);
            DrawEmpty(TrafficCanvas);
            return;
        }
        var last = samples[^1];
        SummaryText.Text = $"最近样本 {last.Time.ToLocalTime():HH:mm:ss} · RTT {last.RttMs:0.0} ms · 丢包 {last.LossPercent:0.0}% · 累计下行 {HumanBytes(last.BytesDown)} · 累计上行 {HumanBytes(last.BytesUp)} · 样本 {samples.Count}/{_vm.Timeline.MaxSamples}";
        RangeText.Text = $"记录区间 {samples[0].Time.ToLocalTime():HH:mm:ss} – {last.Time.ToLocalTime():HH:mm:ss}（最多保留 {_vm.Timeline.MaxSamples} 个样本，约 15 分钟）；重连后的间隔表示连接中断。";
        DrawSeries(RttCanvas, samples, s => s.RttMs, Color.FromRgb(69, 224, 192), 1.15, 0, v => $"{v:0} ms");
        RttRangeText.Text = $"最高 {samples.Max(s => s.RttMs):0} ms · 当前 {last.RttMs:0.0} ms";
        DrawSeries(LossCanvas, samples, s => s.LossPercent, Color.FromRgb(247, 185, 85), 1.15, 1.5, v => $"{v:0.0}%");
        LossRangeText.Text = $"最高 {samples.Max(s => s.LossPercent):0.0}% · 当前 {last.LossPercent:0.0}%";
        DrawTraffic(TrafficCanvas, samples);
    }

    private static void DrawEmpty(Canvas canvas)
    {
        canvas.Children.Clear();
        if (canvas.ActualWidth < 20) return;
        var label = MakeText("等待链路样本…", 11, ThemeManager.Brush("SecondaryTextBrush", "#7F96B2"));
        Canvas.SetLeft(label, Math.Max(8, (canvas.ActualWidth - 110) / 2));
        Canvas.SetTop(label, Math.Max(8, (canvas.ActualHeight - 18) / 2));
        canvas.Children.Add(label);
    }

    private static void DrawSeries(Canvas canvas, IReadOnlyList<ConnectionSample> samples,
        Func<ConnectionSample, double> selector, Color color, double headroom, double minimumMax, Func<double, string> formatMax)
    {
        canvas.Children.Clear();
        var width = canvas.ActualWidth;
        var height = canvas.ActualHeight;
        if (width < 30 || height < 30) return;
        var values = samples.Select(selector).ToArray();
        var max = Math.Max(minimumMax, values.Length == 0 ? 0 : values.Max()) * headroom;
        if (max <= 0) max = 1;
        DrawGridAndAxis(canvas, width, height, max, formatMax);
        var line = new Polyline
        {
            Stroke = Frozen(color),
            StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        for (var i = 0; i < values.Length; i++)
            line.Points.Add(PointFor(i, values.Length, values[i], max, width, height));
        canvas.Children.Add(line);
        DrawTimeLabels(canvas, samples, width, height);
    }

    private static void DrawTraffic(Canvas canvas, IReadOnlyList<ConnectionSample> samples)
    {
        canvas.Children.Clear();
        var width = canvas.ActualWidth;
        var height = canvas.ActualHeight;
        if (width < 30 || height < 30) return;
        var max = Math.Max(1, samples.Max(s => Math.Max(s.BytesDown, s.BytesUp))) * 1.1;
        DrawGridAndAxis(canvas, width, height, max, HumanBytes);
        foreach (var (selector, color) in new (Func<ConnectionSample, double>, Color)[]
                 {
                     (s => s.BytesDown, Color.FromRgb(139, 140, 255)),
                     (s => s.BytesUp, Color.FromRgb(69, 224, 192))
                 })
        {
            var line = new Polyline
            {
                Stroke = Frozen(color),
                StrokeThickness = 2,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            for (var i = 0; i < samples.Count; i++)
                line.Points.Add(PointFor(i, samples.Count, selector(samples[i]), max, width, height));
            canvas.Children.Add(line);
        }
        DrawTimeLabels(canvas, samples, width, height);
    }

    private static void DrawGridAndAxis(Canvas canvas, double width, double height, double max, Func<double, string> formatMax)
    {
        var grid = ThemeManager.Brush("T_233957", "#233957");
        for (var i = 0; i <= 3; i++)
        {
            var y = ChartTop + (height - ChartTop - ChartBottom) * i / 3d;
            canvas.Children.Add(new Line
            {
                X1 = ChartLeft, X2 = width - ChartRight, Y1 = y, Y2 = y,
                Stroke = grid, StrokeThickness = 1, Opacity = i == 3 ? 0.9 : 0.45
            });
        }
        var axis = MakeText(formatMax(max), 9.5, ThemeManager.Brush("SecondaryTextBrush", "#7F96B2"));
        Canvas.SetLeft(axis, ChartLeft + 2);
        Canvas.SetTop(axis, 0);
        canvas.Children.Add(axis);
    }

    private static void DrawTimeLabels(Canvas canvas, IReadOnlyList<ConnectionSample> samples, double width, double height)
    {
        if (samples.Count == 0) return;
        var brush = ThemeManager.Brush("SecondaryTextBrush", "#7F96B2");
        var first = MakeText(samples[0].Time.ToLocalTime().ToString("HH:mm:ss"), 9.5, brush);
        Canvas.SetLeft(first, ChartLeft);
        Canvas.SetTop(first, height - ChartBottom + 3);
        canvas.Children.Add(first);
        if (samples.Count >= 3)
        {
            var mid = MakeText(samples[samples.Count / 2].Time.ToLocalTime().ToString("HH:mm:ss"), 9.5, brush);
            Canvas.SetLeft(mid, Math.Max(ChartLeft, width / 2 - 20));
            Canvas.SetTop(mid, height - ChartBottom + 3);
            canvas.Children.Add(mid);
        }
        var last = MakeText(samples[^1].Time.ToLocalTime().ToString("HH:mm:ss"), 9.5, brush);
        Canvas.SetLeft(last, Math.Max(ChartLeft, width - ChartRight - 44));
        Canvas.SetTop(last, height - ChartBottom + 3);
        canvas.Children.Add(last);
    }

    private const double ChartLeft = 6;
    private const double ChartRight = 6;
    private const double ChartTop = 14;
    private const double ChartBottom = 18;

    private static Point PointFor(int index, int count, double value, double max, double width, double height)
    {
        var x = ChartLeft + (count <= 1 ? 0.5 : index / (double)(count - 1)) * (width - ChartLeft - ChartRight);
        var ratio = Math.Clamp(value / max, 0, 1);
        var y = ChartTop + (height - ChartTop - ChartBottom) * (1 - ratio);
        return new Point(x, y);
    }

    private static TextBlock MakeText(string text, double size, Brush brush) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = brush
    };

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static string HumanBytes(double bytes)
    {
        if (double.IsNaN(bytes) || bytes < 0) bytes = 0;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{value:0} B" : $"{value:0.0} {units[unit]}";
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
