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

    public event EventHandler? BackRequested;

    public TelemetryView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        RateCanvas.SizeChanged += (_, _) => RedrawRateChart();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_themeSubscribed)
        {
            ThemeManager.ThemeChanged += OnThemeChanged;
            _themeSubscribed = true;
        }
        RedrawRateChart();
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
        _telemetry = DataContext as TelemetryViewModel;
        if (_telemetry is not null) _telemetry.PropertyChanged += OnTelemetryChanged;
        RedrawRateChart();
    }

    private void OnTelemetryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TelemetryViewModel.RateHistory)) RedrawRateChart();
    }

    private void OnThemeChanged(object? sender, EventArgs e) => RedrawRateChart();

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void RedrawRateChart()
    {
        if (!IsLoaded) return;
        var width = RateCanvas.ActualWidth;
        var height = RateCanvas.ActualHeight;
        if (width < 24 || height < 18) return;

        RateCanvas.Children.Clear();
        var gridBrush = ThemeManager.Brush("T_21334D", "#21334D");
        for (var i = 1; i <= 3; i++)
        {
            var y = (height - 8) * i / 3d + 4;
            RateCanvas.Children.Add(new Line
            {
                X1 = 0, X2 = width, Y1 = y, Y2 = y,
                Stroke = gridBrush, StrokeThickness = 1,
                Opacity = i == 3 ? 0.9 : 0.5,
                IsHitTestVisible = false
            });
        }

        var accentBrush = ThemeManager.Brush("AccentBrush", "#45E0C0");
        var mutedBrush = ThemeManager.Brush("MutedTextBrush", "#7088A5");
        var rates = _telemetry?.RateHistory;
        if (rates is null || rates.Count == 0)
        {
            var label = new TextBlock
            {
                Text = "等待实时速率样本…",
                FontSize = 11,
                Foreground = mutedBrush,
                Width = width,
                TextAlignment = TextAlignment.Center
            };
            Canvas.SetLeft(label, 0);
            Canvas.SetTop(label, height / 2 - 9);
            RateCanvas.Children.Add(label);
            return;
        }

        var max = rates.Max();
        if (!double.IsFinite(max) || max <= 0) max = 1;
        max *= 1.15;
        const double top = 5, bottom = 6;
        var plotHeight = Math.Max(1, height - top - bottom);
        var points = new List<Point>(rates.Count);
        for (var i = 0; i < rates.Count; i++)
        {
            var x = rates.Count == 1 ? width / 2 : i * width / (rates.Count - 1);
            var ratio = Math.Clamp(rates[i] / max, 0, 1);
            points.Add(new Point(x, top + plotHeight * (1 - ratio)));
        }

        if (points.Count > 1)
        {
            var area = new StreamGeometry();
            using (var context = area.Open())
            {
                context.BeginFigure(new Point(points[0].X, height - bottom), true, true);
                foreach (var point in points) context.LineTo(point, true, false);
                context.LineTo(new Point(points[^1].X, height - bottom), true, false);
            }
            area.Freeze();

            var accent = accentBrush is SolidColorBrush solid ? solid.Color : Color.FromRgb(69, 224, 192);
            var fill = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            fill.GradientStops.Add(new GradientStop(Color.FromArgb(86, accent.R, accent.G, accent.B), 0));
            fill.GradientStops.Add(new GradientStop(Color.FromArgb(0, accent.R, accent.G, accent.B), 1));
            fill.Freeze();
            RateCanvas.Children.Add(new Path
            {
                Data = area,
                Fill = fill,
                Stroke = null,
                IsHitTestVisible = false
            });

            var line = new Polyline
            {
                Stroke = accentBrush,
                StrokeThickness = 2.4,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            };
            foreach (var point in points) line.Points.Add(point);
            RateCanvas.Children.Add(line);
        }

        var marker = new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = accentBrush,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(marker, points[^1].X - 3.5);
        Canvas.SetTop(marker, points[^1].Y - 3.5);
        RateCanvas.Children.Add(marker);
    }
}
