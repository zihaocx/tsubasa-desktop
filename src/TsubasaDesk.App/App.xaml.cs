using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace TsubasaDesk.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogError("AppDomain", args.ExceptionObject as Exception);
        var args = e.Args;
        var link = args.FirstOrDefault(a => a.StartsWith("tsubasa://", StringComparison.OrdinalIgnoreCase));
        var window = new MainWindow(link);
        MainWindow = window;
        window.Show();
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

    private static string? LogError(string source, Exception? exception)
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
