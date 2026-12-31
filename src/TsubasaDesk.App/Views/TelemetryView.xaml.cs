using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using TsubasaDesk.App.ViewModels;

namespace TsubasaDesk.App.Views;

public partial class TelemetryView : UserControl
{
    private TelemetryViewModel? _telemetry;
    private bool _themeSubscribed;
    private bool? _compactLayout;

    public event EventHandler? HistoryRequested;
    public event EventHandler? DiagnosticsRequested;
    public event EventHandler? ImportRequested;
    public event EventHandler? ManualRequested;

    public TelemetryView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        RateCanvas.SizeChanged += (_, _) => RedrawRateChart();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_themeSubscribed)
        {
            ThemeManager.ThemeChanged += OnThemeChanged;
            _themeSubscribed = true;
        }
        ApplyResponsiveLayout();
        RedrawRateChart();
    }

    private void ApplyResponsiveLayout()
    {
        if (HeroGrid is null) return;
        var compact = ActualWidth < 720;
        if (_compactLayout == compact) return;
        _compactLayout = compact;

        HeroGrid.ColumnDefinitions[0].Width = compact ? new GridLength(1, GridUnitType.Star) : new GridLength(1.25, GridUnitType.Star);
        HeroGrid.ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(0.75, GridUnitType.Star);
        if (compact)
        {
            Grid.SetColumn(HealthPanel, 0);
            Grid.SetRow(HealthPanel, 1);
            HealthPanel.HorizontalAlignment = HorizontalAlignment.Left;
            HealthPanel.Margin = new Thickness(0, 20, 0, 0);
            HeroLatencyPanel.Margin = new Thickness(0);
        }
        else
        {
            Grid.SetColumn(HealthPanel, 1);
            Grid.SetRow(HealthPanel, 0);
            HealthPanel.HorizontalAlignment = HorizontalAlignment.Right;
            HealthPanel.Margin = new Thickness(0, 0, 0, 5);
            HeroLatencyPanel.Margin = new Thickness(0, 0, 30, 0);
        }

        MetricGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        MetricGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
        MetricGrid.ColumnDefinitions[2].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        MetricGrid.ColumnDefinitions[3].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        MetricRaw.Margin = compact ? new Thickness(0, 14, 14, 12) : new Thickness(0, 16, 18, 14);
        MetricRecovered.Padding = compact ? new Thickness(14, 14, 14, 12) : new Thickness(18, 16, 18, 14);
        MetricResidual.Padding = compact ? new Thickness(0, 14, 14, 12) : new Thickness(18, 16, 18, 14);
        MetricTransport.Padding = compact ? new Thickness(14, 14, 14, 12) : new Thickness(18, 16, 18, 14);
        if (compact)
        {
            Grid.SetRow(MetricRaw, 0); Grid.SetColumn(MetricRaw, 0);
            Grid.SetRow(MetricRecovered, 0); Grid.SetColumn(MetricRecovered, 1);
            Grid.SetRow(MetricResidual, 1); Grid.SetColumn(MetricResidual, 0);
            Grid.SetRow(MetricTransport, 1); Grid.SetColumn(MetricTransport, 1);
            MetricRecovered.BorderThickness = new Thickness(1, 0, 0, 0);
            MetricResidual.BorderThickness = new Thickness(0, 1, 0, 0);
            MetricTransport.BorderThickness = new Thickness(1, 1, 0, 0);
        }
        else
        {
            Grid.SetRow(MetricRaw, 0); Grid.SetColumn(MetricRaw, 0);
            Grid.SetRow(MetricRecovered, 0); Grid.SetColumn(MetricRecovered, 1);
            Grid.SetRow(MetricResidual, 0); Grid.SetColumn(MetricResidual, 2);
            Grid.SetRow(MetricTransport, 0); Grid.SetColumn(MetricTransport, 3);
            MetricRecovered.BorderThickness = new Thickness(1, 0, 0, 0);
            MetricResidual.BorderThickness = new Thickness(1, 0, 0, 0);
            MetricTransport.BorderThickness = new Thickness(1, 0, 0, 0);
        }

        LowerGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        LowerGrid.ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        if (compact)
        {
            Grid.SetColumn(ChartPanel, 0);
            Grid.SetRow(ChartPanel, 0);
            Grid.SetColumn(TotalsPanel, 0);
            Grid.SetRow(TotalsPanel, 1);
            ChartPanel.Margin = new Thickness(0);
            TotalsPanel.Margin = new Thickness(0, 22, 0, 0);
        }
        else
        {
            Grid.SetColumn(ChartPanel, 0);
            Grid.SetRow(ChartPanel, 0);
            Grid.SetColumn(TotalsPanel, 1);
            Grid.SetRow(TotalsPanel, 0);
            ChartPanel.Margin = new Thickness(0, 0, 34, 0);
            TotalsPanel.Margin = new Thickness(4, 22, 0, 0);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_themeSubscribed) return;
        ThemeManager.ThemeChanged -= OnThemeChanged;
        _themeSubscribed = false;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_telemetry is not null) _telemetry.PropertyChanged -= OnTelemetryChanged;
        _telemetry = (DataContext as MainViewModel)?.Telemetry;
        if (_telemetry is not null) _telemetry.PropertyChanged += OnTelemetryChanged;
        RedrawRateChart();
    }

    private void OnTelemetryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName == nameof(TelemetryViewModel.RateHistory)
            || e.PropertyName == nameof(TelemetryViewModel.UpRateHistory))
            RedrawRateChart();
    }

    private void OnThemeChanged(object? sender, EventArgs e) => RedrawRateChart();

    private void History_Click(object sender, RoutedEventArgs e) => HistoryRequested?.Invoke(this, EventArgs.Empty);
    private void Diagnostics_Click(object sender, RoutedEventArgs e) => DiagnosticsRequested?.Invoke(this, EventArgs.Empty);
    private void Import_Click(object sender, RoutedEventArgs e) => ImportRequested?.Invoke(this, EventArgs.Empty);
    private void Manual_Click(object sender, RoutedEventArgs e) => ManualRequested?.Invoke(this, EventArgs.Empty);

    private void RedrawRateChart()
    {
        if (!IsLoaded) return;
        var width = RateCanvas.ActualWidth;
        var height = RateCanvas.ActualHeight;
        if (width < 24 || height < 18) return;

        RateCanvas.Children.Clear();
        var gridBrush = ThemeManager.Brush("LineBrush", "#E7E7E4");
        for (var i = 1; i <= 3; i++)
        {
            var y = (height - 14) * i / 3d + 6;
            RateCanvas.Children.Add(new Line
            {
                X1 = 0, X2 = width, Y1 = y, Y2 = y,
                Stroke = gridBrush, StrokeThickness = 1,
                Opacity = 0.8,
                IsHitTestVisible = false
            });
        }

        var down = _telemetry?.RateHistory;
        var up = _telemetry?.UpRateHistory;
        var hasDown = down is { Count: > 0 };
        var hasUp = up is { Count: > 0 };
        if (!hasDown && !hasUp)
        {
            var label = new TextBlock
            {
                Text = "等待实时速率样本…",
                FontSize = 11,
                Foreground = ThemeManager.Brush("MutedTextBrush", "#767672"),
                Width = width,
                TextAlignment = TextAlignment.Center
            };
            Canvas.SetLeft(label, 0);
            Canvas.SetTop(label, height / 2 - 9);
            RateCanvas.Children.Add(label);
            return;
        }

        var max = 1d;
        if (hasDown) max = Math.Max(max, down!.Max());
        if (hasUp) max = Math.Max(max, up!.Max());
        if (!double.IsFinite(max) || max <= 0) max = 1;
        max *= 1.15;

        var downBrush = ThemeManager.Brush("TextBrush", "#111110");
        var upBrush = ThemeManager.Brush("MutedTextBrush", "#767672");
        var downPoints = hasDown ? BuildPoints(down!, max, width, height) : [];
        var upPoints = hasUp ? BuildPoints(up!, max, width, height) : [];

        if (upPoints.Count > 1)
        {
            var line = new Polyline
            {
                Stroke = upBrush,
                StrokeThickness = 1.5,
                StrokeDashArray = new DoubleCollection { 4, 4 },
                StrokeLineJoin = PenLineJoin.Round,
                IsHitTestVisible = false
            };
            foreach (var point in upPoints) line.Points.Add(point);
            RateCanvas.Children.Add(line);
        }
        if (downPoints.Count > 1)
        {
            var line = new Polyline
            {
                Stroke = downBrush,
                StrokeThickness = 2.4,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            };
            foreach (var point in downPoints) line.Points.Add(point);
            RateCanvas.Children.Add(line);
        }
        AddMarker(downPoints, downBrush, 7);
        AddMarker(upPoints, upBrush, 4.5);
    }

    private static List<Point> BuildPoints(IReadOnlyList<double> rates, double max, double width, double height)
    {
        const double top = 5, bottom = 7;
        var plotHeight = Math.Max(1, height - top - bottom);
        var points = new List<Point>(rates.Count);
        for (var i = 0; i < rates.Count; i++)
        {
            var x = rates.Count == 1 ? width / 2 : i * width / (rates.Count - 1);
            var ratio = Math.Clamp(rates[i] / max, 0, 1);
            points.Add(new Point(x, top + plotHeight * (1 - ratio)));
        }
        return points;
    }

    private void AddMarker(List<Point> points, Brush fill, double diameter)
    {
        if (points.Count == 0) return;
        var marker = new Ellipse
        {
            Width = diameter,
            Height = diameter,
            Fill = fill,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(marker, points[^1].X - diameter / 2);
        Canvas.SetTop(marker, points[^1].Y - diameter / 2);
        RateCanvas.Children.Add(marker);
    }
}
