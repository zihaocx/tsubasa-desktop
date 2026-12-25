using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TsubasaDesk.Core.Settings;

/// <summary>
/// Registers the current executable for this Windows user only; no elevation is required.
/// The Run value is preferred. Some locked-down sessions deny .NET registry writes, so the
/// standard per-user Startup folder is used as a fallback.
/// </summary>
public sealed class StartupRegistration
{
    public const string DefaultValueName = "TsubasaDesk";
    public const string AutostartArgument = "--autostart";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ShortcutDescription = "Tsubasa Desk";
    private readonly string _shortcutDirectory;
    private readonly bool _shortcutOnly;

    public string ExecutablePath { get; }
    public string ValueName { get; }
    public string Command => $"\"{ExecutablePath}\" {AutostartArgument}";
    public string ShortcutPath => Path.Combine(_shortcutDirectory, ValueName + ".lnk");
    public string ShortcutDirectory => _shortcutDirectory;

    public static bool IsAutostartLaunch(IEnumerable<string>? arguments) =>
        arguments?.Any(a => string.Equals(a, AutostartArgument, StringComparison.OrdinalIgnoreCase)) == true;

    public StartupRegistration(string executablePath, string valueName = DefaultValueName)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) throw new ArgumentException("Exe path is required.", nameof(executablePath));
        if (string.IsNullOrWhiteSpace(valueName)) throw new ArgumentException("Registry value name is required.", nameof(valueName));
        ExecutablePath = Path.GetFullPath(executablePath);
        ValueName = valueName;
        var overrideDirectory = Environment.GetEnvironmentVariable("TSUBASA_DESK_STARTUP_DIR");
        _shortcutOnly = !string.IsNullOrWhiteSpace(overrideDirectory);
        _shortcutDirectory = !_shortcutOnly
            ? Environment.GetFolderPath(Environment.SpecialFolder.Startup)
            : Path.GetFullPath(overrideDirectory!);
        if (string.IsNullOrWhiteSpace(_shortcutDirectory)) _shortcutDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Start Menu\Programs\Startup");
    }

    public bool IsEnabled() => _shortcutOnly ? IsShortcutEnabled() : IsRegistryEnabled() || IsShortcutEnabled();

    public void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            Exception? registryFailure = null;
            if (!_shortcutOnly)
            {
                try
                {
                    using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true);
                    key.SetValue(ValueName, Command, RegistryValueKind.String);
                }
                catch (Exception ex) when (IsAccessDenied(ex)) { registryFailure = ex; }

                if (IsRegistryEnabled())
                {
                    // Remove a fallback left by an earlier restricted session, avoiding a double start.
                    TryDeleteShortcut();
                    return;
                }
            }

            try
            {
                Directory.CreateDirectory(ShortcutDirectory);
                var link = new ShortcutFile(ShortcutPath);
                link.Create(ExecutablePath);
            }
            catch (Exception ex)
            {
                if (registryFailure is not null) throw new UnauthorizedAccessException("Neither the Run key nor the Startup folder could be updated.", ex);
                throw;
            }
            if (!IsShortcutEnabled()) throw new InvalidOperationException("The startup shortcut did not persist.");
            return;
        }

        Exception? failure = null;
        if (!_shortcutOnly)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
                if (key?.GetValue(ValueName) is not null) key.DeleteValue(ValueName, false);
            }
            catch (Exception ex) when (IsAccessDenied(ex)) { failure = ex; }
        }
        try { if (File.Exists(ShortcutPath)) File.Delete(ShortcutPath); }
        catch (Exception ex) when (IsAccessDenied(ex) || ex is IOException) { failure ??= ex; }
        if (IsEnabled()) throw new UnauthorizedAccessException("The startup registration could not be removed.", failure);
    }

    private bool IsRegistryEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
        return key?.GetValue(ValueName) is string command &&
               string.Equals(command.Trim(), Command, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsShortcutEnabled()
    {
        if (!File.Exists(ShortcutPath)) return false;
        try
        {
            var (target, arguments) = new ShortcutFile(ShortcutPath).Read();
            return string.Equals(Path.GetFullPath(target), ExecutablePath, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(arguments.Trim(), AutostartArgument, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }

    private void TryDeleteShortcut()
    {
        try { if (File.Exists(ShortcutPath)) File.Delete(ShortcutPath); }
        catch (Exception ex) when (IsAccessDenied(ex) || ex is IOException) { /* The Run entry is already sufficient. */ }
    }

    private static bool IsAccessDenied(Exception ex) => ex is UnauthorizedAccessException or System.Security.SecurityException;

    private sealed class ShortcutFile
    {
        private readonly string _path;
        private readonly Type _shellType;

        public ShortcutFile(string path)
        {
            _path = path;
            _shellType = Type.GetTypeFromProgID("WScript.Shell")
                ?? throw new PlatformNotSupportedException("Windows Script Host is not available.");
        }

        public void Create(string executablePath)
        {
            dynamic? shell = null;
            dynamic? shortcut = null;
            try
            {
                shell = Activator.CreateInstance(_shellType) ?? throw new InvalidOperationException("Windows Script Host could not be started.");
                shortcut = shell.CreateShortcut(_path);
                shortcut.TargetPath = executablePath;
                shortcut.Arguments = AutostartArgument;
                shortcut.WorkingDirectory = Path.GetDirectoryName(executablePath) ?? "";
                shortcut.WindowStyle = 1;
                shortcut.Description = ShortcutDescription;
                shortcut.Save();
            }
            finally
            {
                if (shortcut is not null) Marshal.FinalReleaseComObject(shortcut);
                if (shell is not null) Marshal.FinalReleaseComObject(shell);
            }
        }

        public string ReadTarget()
        {
            return Read().Target;
        }

        public (string Target, string Arguments) Read()
        {
            dynamic? shell = null;
            dynamic? shortcut = null;
            try
            {
                shell = Activator.CreateInstance(_shellType) ?? throw new InvalidOperationException("Windows Script Host could not be started.");
                shortcut = shell.CreateShortcut(_path);
                return ((string?)shortcut.TargetPath ?? "", (string?)shortcut.Arguments ?? "");
            }
            finally
            {
                if (shortcut is not null) Marshal.FinalReleaseComObject(shortcut);
                if (shell is not null) Marshal.FinalReleaseComObject(shell);
            }
        }
    }
}
