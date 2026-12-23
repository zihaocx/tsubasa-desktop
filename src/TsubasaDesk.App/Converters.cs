using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace TsubasaDesk.App;

/// <summary>Six calm, saturated node avatars; stable for a given node name.</summary>
public sealed class AvatarBrushConverter : IValueConverter
{
    private static readonly (string From, string To)[] Palette =
    [
        ("#2DD4BF", "#0EA5E9"),
        ("#A78BFA", "#6366F1"),
        ("#FBBF24", "#F97316"),
        ("#FB7185", "#C026D3"),
        ("#60A5FA", "#2563EB"),
        ("#34D399", "#0D9488")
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
