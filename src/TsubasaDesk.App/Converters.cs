using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace TsubasaDesk.App;

/// <summary>Monochrome node avatars; stable for a given node name.</summary>
public sealed class AvatarBrushConverter : IValueConverter
{
    private static readonly (string From, string To)[] Palette =
    [
        ("#111110", "#3A3A38"),
        ("#242422", "#5F5F5B"),
        ("#111110", "#767672"),
        ("#2E2E2C", "#8F8F8B"),
        ("#272725", "#A8A8A4"),
        ("#4A4A47", "#767672")
    ];

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var index = value is int i ? Math.Abs(i) % Palette.Length : 0;
        var brush = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1)
        };
        brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(Palette[index].From), 0));
        brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(Palette[index].To), 1));
        brush.Freeze();
        return brush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
