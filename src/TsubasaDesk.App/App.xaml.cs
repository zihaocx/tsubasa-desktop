using System.IO;
using System.Windows;
using System.Windows.Threading;
using TsubasaDesk.Core.Settings;
using TsubasaDesk.Core.Updates;

namespace TsubasaDesk.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length > 0 && e.Args[0].Equals("--apply-update", StringComparison.OrdinalIgnoreCase))
        {
            // Headless self-update helper mode: wait for the old process, copy files, relaunch.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            if (!AppUpdateService.TryParseUpdaterArguments(e.Args, out var updaterRequest))
            {
                Shutdown(2);
                return;
            }
            var exitCode = Task.Run(() => AppUpdateService.RunUpdaterAsync(updaterRequest)).GetAwaiter().GetResult();
            Shutdown(exitCode);
            return;
        }
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogError("AppDomain", args.ExceptionObject as Exception);
        var settingsStore = new SettingsStore();
        var settings = settingsStore.Load();
        var startup = TsubasaDesk.App.MainWindow.CreateStartupRegistration();
        try
        {
            // Keep the Run entry pointed at the executable the user actually launched.
            // The preference itself is only changed through the Settings window.
            if (settings.LaunchAtStartup) startup.SetEnabled(true);
            var registered = startup.IsEnabled();
            if (registered != settings.LaunchAtStartup)
            {
                settings.LaunchAtStartup = registered;
                try { settingsStore.Save(settings); } catch (Exception ex) { LogError("Settings", ex); }
            }
        }
        catch (Exception ex) { LogError("StartupRegistration", ex); }
        try { ThemeManager.Apply(settings.Theme); }
        catch (Exception ex)
        {
            LogError("Theme", ex);
            settings.Theme = AppTheme.Dark;
            ThemeManager.Apply(AppTheme.Dark);
        }
        try { Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged; }
        catch (Exception ex) { LogError("ThemeWatcher", ex); }
        var args = e.Args;
        var link = args.FirstOrDefault(a => a.StartsWith("tsubasa://", StringComparison.OrdinalIgnoreCase));
        var startHidden = StartupRegistration.IsAutostartLaunch(args) && settings.AutoConnectOnStartup;
        var window = new MainWindow(link, settingsStore, settings, startHidden);
        if (startHidden)
        {
            // Avoid a window flash between Show() and Loaded when starting in the background.
            window.Opacity = 0;
            window.ShowInTaskbar = false;
        }
        MainWindow = window;
        window.Show();
    }

    private static void OnUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (ThemeManager.RequestedTheme != AppTheme.System) return;
        try
        {
            Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
            {
                try { ThemeManager.RefreshSystemTheme(); }
                catch (Exception ex) { LogError("ThemeRefresh", ex); }
            }));
        }
        catch (Exception) { }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var log = LogError("Dispatcher", e.Exception);
        MessageBox.Show(
            $"Tsubasa Desk 遇到了一个未处理的错误，已停止操作。\n\n{e.Exception.GetType().Name}: {e.Exception.Message}\n\n{(log is null ? "错误日志写入失败。" : $"错误日志：{log}")}",
            "Tsubasa Desk", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private static string ErrorLogPath()
    {
        var overrideDir = Environment.GetEnvironmentVariable("TSUBASA_DESK_DATA_DIR");
        var directory = string.IsNullOrWhiteSpace(overrideDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TsubasaDesk")
            : overrideDir;
        return Path.Combine(directory, "logs", "error.log");
    }

    internal static string? LogError(string source, Exception? exception)
    {
        var text = $"[{DateTimeOffset.Now:O}] {source}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}";
        var paths = new[]
        {
            ErrorLogPath(),
            Path.Combine(AppContext.BaseDirectory, "logs", "error.log"),
            Path.Combine(Path.GetTempPath(), "TsubasaDesk-error.log")
        };
        foreach (var path in paths)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, text);
                return path;
            }
            catch
            {
                // Try the next location; logging must never mask the original error.
            }
        }
        return null;
    }
}
