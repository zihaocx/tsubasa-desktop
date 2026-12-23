using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TsubasaDesk.Core.Settings;

namespace TsubasaDesk.App.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsStore _settingsStore;
    private readonly StartupRegistration _startup;
    private readonly AppSettings _settings;
    private bool _ready;

    public SettingsWindow(SettingsStore settingsStore, StartupRegistration startup, AppSettings settings)
    {
        _settingsStore = settingsStore;
        _startup = startup;
        _settings = settings;
        InitializeComponent();
        LoadControls();
        Loaded += (_, _) => (DarkThemeOption.IsChecked == true ? DarkThemeOption : LightThemeOption).Focus();
    }

    private void LoadControls()
    {
        _ready = false;
        try
        {
            // The per-user Run entry is the source of truth for this switch.
            _settings.LaunchAtStartup = _startup.IsEnabled();
            StartupToggle.IsChecked = _settings.LaunchAtStartup;
        }
        catch (Exception ex)
        {
            App.LogError("StartupRegistration.Read", ex);
            StartupToggle.IsChecked = _settings.LaunchAtStartup;
            ShowFeedback("暂时无法读取开机自启动状态，请检查当前用户的启动项权限。", true);
        }
        DarkThemeOption.IsChecked = _settings.Theme == AppTheme.Dark;
        LightThemeOption.IsChecked = _settings.Theme == AppTheme.Light;
        MinimizeOption.IsChecked = _settings.CloseAction == CloseWindowAction.Minimize;
        ExitOption.IsChecked = _settings.CloseAction == CloseWindowAction.Exit;
        _ready = true;
    }

    private void ThemeOption_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not FrameworkElement { Tag: string tag }) return;
        var theme = string.Equals(tag, nameof(AppTheme.Light), StringComparison.Ordinal) ? AppTheme.Light : AppTheme.Dark;
        if (_settings.Theme == theme) return;
        try { ThemeManager.Apply(theme); }
        catch (Exception)
        {
            ShowFeedback("无法加载所选主题，已保留当前外观。", true);
            return;
        }
        _settings.Theme = theme;
        if (TrySaveSettings()) ShowFeedback(theme == AppTheme.Light ? "已切换到浅色主题。" : "已切换到深色主题。");
    }

    private void StartupToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        var enabled = StartupToggle.IsChecked == true;
        var previous = _settings.LaunchAtStartup;
        try
        {
            _startup.SetEnabled(enabled);
            var actual = _startup.IsEnabled();
            if (actual != enabled) throw new InvalidOperationException("The startup registration did not persist.");
            _settings.LaunchAtStartup = actual;
            if (TrySaveSettings()) ShowFeedback(actual ? "已开启开机自启动。" : "已关闭开机自启动。");
        }
        catch (Exception ex)
        {
            App.LogError("StartupRegistration.Write", ex);
            _ready = false;
            _settings.LaunchAtStartup = previous;
            try { StartupToggle.IsChecked = previous; } catch (Exception) { }
            _ready = true;
            ShowFeedback("无法更改开机自启动，请检查当前用户的启动项权限后重试。", true);
        }
    }

    private void CloseOption_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not FrameworkElement { Tag: string tag }) return;
        var action = string.Equals(tag, nameof(CloseWindowAction.Exit), StringComparison.Ordinal) ? CloseWindowAction.Exit : CloseWindowAction.Minimize;
        if (_settings.CloseAction == action) return;
        _settings.CloseAction = action;
            if (TrySaveSettings()) ShowFeedback(action == CloseWindowAction.Minimize ? "关闭主窗口时将隐藏到系统托盘并保持连接；右键托盘图标可选择退出。" : "关闭主窗口时将安全断开并退出。");
    }

    private bool TrySaveSettings()
    {
        try
        {
            _settingsStore.Save(_settings);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            App.LogError("Settings.Save", ex);
            ShowFeedback("设置已在本次运行中生效，但无法写入本机设置文件。", true);
            return false;
        }
    }

    private void ShowFeedback(string message, bool isError = false)
    {
        FeedbackText.Text = message;
        FeedbackText.SetResourceReference(TextBlock.ForegroundProperty, isError ? "ErrorTextBrush" : "SuccessTextBrush");
    }

    private void Done_Click(object sender, RoutedEventArgs e) => Close();
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } }
    }
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }
}
