using System.Windows;
using System.Windows.Media;
using TsubasaDesk.Core.Settings;

namespace TsubasaDesk.App;

/// <summary>Swaps the application palette at runtime; all surfaces reference brushes dynamically.</summary>
public static class ThemeManager
{
    private const string DarkUri = "pack://application:,,,/TsubasaDesk;component/Themes/DarkTheme.xaml";
    private const string LightUri = "pack://application:,,,/TsubasaDesk;component/Themes/LightTheme.xaml";

    public static AppTheme Current { get; private set; } = AppTheme.Dark;
    public static event EventHandler? ThemeChanged;

    public static void Apply(AppTheme theme)
    {
        var app = Application.Current ?? throw new InvalidOperationException("The application resources are not ready.");
        var dictionary = new ResourceDictionary
        {
            Source = new Uri(theme == AppTheme.Light ? LightUri : DarkUri, UriKind.Absolute)
        };
        var merged = app.Resources.MergedDictionaries;
        merged.Clear();
        merged.Add(dictionary);
        Current = theme;
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Creates a frozen brush from the active palette, or from a dark-theme fallback if unavailable.</summary>
    public static Brush Brush(string resourceKey, string fallback)
    {
        if (Application.Current?.TryFindResource(resourceKey) is Brush brush) return brush;
        var created = new SolidColorBrush((Color)ColorConverter.ConvertFromString(fallback));
        created.Freeze();
        return created;
    }
}
