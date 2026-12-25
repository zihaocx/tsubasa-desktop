using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using TsubasaDesk.Core.Settings;

namespace TsubasaDesk.App;

/// <summary>Swaps the application palette at runtime; all surfaces reference brushes dynamically.</summary>
public static class ThemeManager
{
    private const string DarkUri = "pack://application:,,,/TsubasaDesk;component/Themes/DarkTheme.xaml";
    private const string LightUri = "pack://application:,,,/TsubasaDesk;component/Themes/LightTheme.xaml";

    public static AppTheme Current { get; private set; } = AppTheme.Dark;
    public static AppTheme RequestedTheme { get; private set; } = AppTheme.Dark;
    public static event EventHandler? ThemeChanged;

    public static void Apply(AppTheme theme)
    {
        RequestedTheme = theme;
        var effective = theme == AppTheme.System ? ResolveSystemTheme() : theme;
        var app = Application.Current ?? throw new InvalidOperationException("The application resources are not ready.");
        var dictionary = new ResourceDictionary
        {
            Source = new Uri(effective == AppTheme.Light ? LightUri : DarkUri, UriKind.Absolute)
        };
        var merged = app.Resources.MergedDictionaries;
        merged.Clear();
        merged.Add(dictionary);
        Current = effective == AppTheme.Light ? AppTheme.Light : AppTheme.Dark;
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Re-evaluates the Windows app theme when the user requested "follow system".</summary>
    public static void RefreshSystemTheme()
    {
        if (RequestedTheme == AppTheme.System) Apply(AppTheme.System);
    }

    public static AppTheme ResolveSystemTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false);
            return key?.GetValue("AppsUseLightTheme") is int value && value != 0 ? AppTheme.Light : AppTheme.Dark;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return AppTheme.Dark;
        }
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
