using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using TsubasaDesk.Core.Diagnostics;

namespace TsubasaDesk.Core.Networking;

/// <summary>One persisted Internet Settings value, including whether it existed at all.</summary>
public sealed record ProxyRegistryValue(bool Exists, string Kind, string? Value)
{
    public static ProxyRegistryValue Missing { get; } = new(false, "", null);
}

public sealed record SystemProxyRegistryState(
    ProxyRegistryValue ProxyEnable,
    ProxyRegistryValue ProxyServer,
    ProxyRegistryValue ProxyOverride,
    ProxyRegistryValue AutoConfigUrl);

/// <summary>Abstraction over the current user's WinINET proxy settings for tests and recovery.</summary>
public interface ISystemProxyBackend
{
    SystemProxyRegistryState Read();
    void Apply(string server, string bypassList);
    void Restore(SystemProxyRegistryState state);
}

/// <summary>Current-user Internet Settings. Changing these values does not require elevation.</summary>
public sealed class RegistrySystemProxyBackend : ISystemProxyBackend
{
    internal const string SettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    public const string LocalBypass = "<local>;localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*";

    private const int InternetOptionRefresh = 37;
    private const int InternetOptionSettingsChanged = 39;

    private static readonly UIntPtr CurrentUserRoot = new(0x80000001u);
    private const uint KeyQueryValue = 0x0001;
    private const uint KeySetValue = 0x0002;
    private const uint RegistryString = 1;
    private const uint RegistryDword = 4;
    private const int ErrorSuccess = 0;
    private const int ErrorFileNotFound = 2;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern int RegOpenKeyExW(UIntPtr key, string subKey, uint options, uint desiredAccess, out UIntPtr result);

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern int RegCloseKey(UIntPtr key);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern int RegSetValueExW(UIntPtr key, string name, uint reserved, uint type, byte[] data, uint dataLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern int RegDeleteValueW(UIntPtr key, string name);

    [DllImport("wininet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InternetSetOption(IntPtr internet, int option, IntPtr buffer, int bufferLength);

    public SystemProxyRegistryState Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(SettingsKey, writable: false)
            ?? throw new InvalidOperationException("无法读取当前用户的 Windows Internet 设置。");
        return new SystemProxyRegistryState(
            ReadValue(key, "ProxyEnable"),
            ReadValue(key, "ProxyServer"),
            ReadValue(key, "ProxyOverride"),
            ReadValue(key, "AutoConfigURL"));
    }

    public void Apply(string server, string bypassList)
    {
        try
        {
            // Prefer the native API: some restricted desktop shells allow it to update the
            // signed-in user's own WinINET values while managed writable views are blocked.
            var key = OpenWritable();
            try
            {
                // Enable is written last, so Windows never sees a half-written proxy configuration.
                WriteString(key, "ProxyOverride", bypassList);
                WriteString(key, "ProxyServer", server);
                DeleteValue(key, "AutoConfigURL");
                WriteDword(key, "ProxyEnable", 1);
            }
            finally
            {
                RegCloseKey(key);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            // Conversely, certain application sandboxes expose the managed HKCU view but deny
            // advapi32 directly. Both paths change only this user's WinINET values.
            using var key = OpenManagedWritable();
            key.SetValue("ProxyOverride", bypassList, RegistryValueKind.String);
            key.SetValue("ProxyServer", server, RegistryValueKind.String);
            key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
            key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
        }
        NotifyWinInet();
    }

    public void Restore(SystemProxyRegistryState state)
    {
        try
        {
            var key = OpenWritable();
            try
            {
                // Restore the enabled flag first: if a later write fails, the user is not left
                // pointing at our local port while the app is shutting down.
                RestoreValue(key, "ProxyEnable", state.ProxyEnable);
                RestoreValue(key, "ProxyServer", state.ProxyServer);
                RestoreValue(key, "ProxyOverride", state.ProxyOverride);
                RestoreValue(key, "AutoConfigURL", state.AutoConfigUrl);
            }
            finally
            {
                RegCloseKey(key);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            using var key = OpenManagedWritable();
            RestoreManagedValue(key, "ProxyEnable", state.ProxyEnable);
            RestoreManagedValue(key, "ProxyServer", state.ProxyServer);
            RestoreManagedValue(key, "ProxyOverride", state.ProxyOverride);
            RestoreManagedValue(key, "AutoConfigURL", state.AutoConfigUrl);
        }
        NotifyWinInet();
    }

    private static RegistryKey OpenManagedWritable() =>
        Registry.CurrentUser.OpenSubKey(SettingsKey, writable: true)
        ?? throw new UnauthorizedAccessException("Windows 拒绝了当前用户 Internet 设置的写入权限。");

    private static void RestoreManagedValue(RegistryKey key, string name, ProxyRegistryValue value)
    {
        if (!value.Exists)
        {
            key.DeleteValue(name, throwOnMissingValue: false);
            return;
        }
        switch (value.Kind)
        {
            case "Dword" when int.TryParse(value.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number):
                key.SetValue(name, number, RegistryValueKind.DWord);
                break;
            case "String":
                key.SetValue(name, value.Value ?? "", RegistryValueKind.String);
                break;
            default:
                throw new InvalidOperationException($"保存的 Windows 代理设置 {name} 无法还原。");
        }
    }

    private static UIntPtr OpenWritable()
    {
        var error = RegOpenKeyExW(CurrentUserRoot, SettingsKey, 0, KeyQueryValue | KeySetValue, out var key);
        if (error != ErrorSuccess)
            throw new UnauthorizedAccessException($"Windows 拒绝了当前用户 Internet 设置的写入权限（Win32 错误 {error}）。");
        return key;
    }

    private static void WriteString(UIntPtr key, string name, string value)
    {
        var data = Encoding.Unicode.GetBytes(value + "\0");
        SetValue(key, name, RegistryString, data);
    }

    private static void WriteDword(UIntPtr key, string name, int value) =>
        SetValue(key, name, RegistryDword, BitConverter.GetBytes(value));

    private static void SetValue(UIntPtr key, string name, uint type, byte[] data)
    {
        var error = RegSetValueExW(key, name, 0, type, data, (uint)data.Length);
        if (error != ErrorSuccess)
            throw new IOException($"无法写入 Windows 代理设置 {name}（Win32 错误 {error}）。");
    }

    private static void DeleteValue(UIntPtr key, string name)
    {
        var error = RegDeleteValueW(key, name);
        if (error != ErrorSuccess && error != ErrorFileNotFound)
            throw new IOException($"无法清除 Windows 代理设置 {name}（Win32 错误 {error}）。");
    }

    private static ProxyRegistryValue ReadValue(RegistryKey key, string name)
    {
        var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value is null) return ProxyRegistryValue.Missing;
        if (value is int number)
            return new ProxyRegistryValue(true, "Dword", number.ToString(CultureInfo.InvariantCulture));
        if (value is string text) return new ProxyRegistryValue(true, "String", text);
        throw new InvalidOperationException($"Windows 代理设置 {name} 的值类型不受支持。");
    }

    private static void RestoreValue(UIntPtr key, string name, ProxyRegistryValue value)
    {
        if (!value.Exists)
        {
            DeleteValue(key, name);
            return;
        }
        switch (value.Kind)
        {
            case "Dword" when int.TryParse(value.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number):
                WriteDword(key, name, number);
                break;
            case "String":
                WriteString(key, name, value.Value ?? "");
                break;
            default:
                throw new InvalidOperationException($"保存的 Windows 代理设置 {name} 无法还原。");
        }
    }

    private static void NotifyWinInet()
    {
        // Let already-running browsers and WinINET clients pick up the change immediately.
        InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }
}

/// <summary>Crash-safe owner of the Windows system proxy. Original user settings are restored on disconnect.</summary>
public sealed class SystemProxyManager
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly ISystemProxyBackend _backend;
    private readonly AppLog? _log;
    private readonly object _gate = new();
    private bool _managed;
    private bool _pendingRollback;
    private string _address = "";
    private string _managedBypass = "";

    public string BackupPath { get; }
    public bool IsManaged { get { lock (_gate) return _managed; } }
    /// <summary>True when this process failed to finish rolling back an activation attempt.</summary>
    public bool HasPendingRollback { get { lock (_gate) return _pendingRollback; } }

    public SystemProxyManager(string backupPath, ISystemProxyBackend backend, AppLog? log = null)
    {
        BackupPath = backupPath ?? throw new ArgumentNullException(nameof(backupPath));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _log = log;
    }

    /// <summary>Uses the real Windows settings, with a per-user backup beside the encrypted node vault.</summary>
    public static SystemProxyManager CreateForCurrentUser(string dataDirectory, AppLog? log = null) =>
        new(Path.Combine(dataDirectory, "system-proxy-backup.json"), new RegistrySystemProxyBackend(), log);

    private sealed record Backup(
        int FormatVersion,
        int OwnerPid,
        DateTimeOffset CapturedAt,
        string ManagedServer,
        string ManagedBypass,
        SystemProxyRegistryState Original);

    /// <summary>Restores settings left behind by a previous process that crashed or was terminated.</summary>
    public bool TryRecoverPending(out string message)
    {
        lock (_gate)
        {
            message = "";
            if (_managed || !File.Exists(BackupPath))
            {
                _pendingRollback = false;
                return false;
            }
            Backup backup;
            try
            {
                backup = JsonSerializer.Deserialize<Backup>(File.ReadAllText(BackupPath), JsonOptions)
                    ?? throw new InvalidDataException("备份为空。");
            }
            catch (Exception ex)
            {
                _pendingRollback = true;
                message = $"检测到系统代理恢复文件，但无法读取：{ex.Message}";
                _log?.Warn(message);
                return false;
            }
            try
            {
                var current = _backend.Read();
                if (current == backup.Original)
                {
                    // Activation was refused before changing any value (or was already undone).
                    TryDeleteBackup();
                    _pendingRollback = false;
                    message = "连接前的 Windows 系统代理设置保持原样。";
                    _log?.Info(message);
                    return true;
                }
                if (!StillOwns(current, backup))
                {
                    TryDeleteBackup();
                    _pendingRollback = false;
                    message = "上次异常退出后系统代理已被其他程序修改，已保留当前设置。";
                    _log?.Info(message);
                    return false;
                }
                _backend.Restore(backup.Original);
                TryDeleteBackup();
                _pendingRollback = false;
                message = "已恢复上次异常退出前的 Windows 系统代理设置。";
                _log?.Info(message);
                return true;
            }
            catch (Exception ex)
            {
                message = $"恢复 Windows 系统代理设置失败：{ex.Message}";
                _log?.Error(message);
                return false;
            }
        }
    }

    public bool TryEnable(string server, out string message)
    {
        lock (_gate)
        {
            message = "";
            if (string.IsNullOrWhiteSpace(server))
            {
                message = "本地代理尚未就绪，无法设置系统代理。";
                return false;
            }
            if (_managed && string.Equals(_address, server, StringComparison.Ordinal))
            {
                message = $"Windows 系统代理已指向 {server}。";
                return true;
            }
            if (File.Exists(BackupPath))
            {
                message = "发现尚未恢复的系统代理备份；请先恢复或重启 Tsubasa Desk，未覆盖原设置。";
                _log?.Warn(message);
                return false;
            }
            SystemProxyRegistryState original;
            try
            {
                original = _backend.Read();
                var existing = original.ProxyOverride.Exists ? original.ProxyOverride.Value ?? "" : "";
                var bypass = string.IsNullOrWhiteSpace(existing) ? RegistrySystemProxyBackend.LocalBypass
                    : existing.Contains("<local>", StringComparison.OrdinalIgnoreCase) ? existing
                    : existing.TrimEnd(';') + ";" + RegistrySystemProxyBackend.LocalBypass;
                var backup = new Backup(1, Environment.ProcessId, DateTimeOffset.Now, server, bypass, original);
                WriteBackup(backup);
                _pendingRollback = false;
                try
                {
                    _backend.Apply(server, bypass);
                }
                catch (Exception applyError)
                {
                    // Best effort to remove a partial change. Keep the backup if this also fails.
                    try
                    {
                        _backend.Restore(original);
                        TryDeleteBackup();
                    }
                    catch (Exception rollbackError)
                    {
                        _pendingRollback = true;
                        _log?.Error($"系统代理部分写入后的回滚失败：{rollbackError}");
                    }
                    throw new InvalidOperationException("写入 Windows 系统代理设置失败。", applyError);
                }
                _address = server;
                _managedBypass = bypass;
                _managed = true;
                _pendingRollback = false;
                message = $"Windows 系统代理已启用，HTTP/HTTPS 流量将经 {server} 进入加密隧道。";
                _log?.Info($"系统代理已接管：ProxyEnable=1，ProxyServer={server}；已备份原设置。");
                return true;
            }
            catch (Exception ex)
            {
                // A retained backup is only for recovery. It does not mean that Windows
                // accepted our proxy values, so never report takeover until Apply succeeds.
                _managed = false;
                message = $"无法启用 Windows 系统代理：{ex.Message}。本地代理仍可使用，隧道不受影响。";
                _log?.Error(message);
                _log?.Error($"系统代理接管诊断：{ex}");
                return false;
            }
        }
    }

    /// <summary>Restores the exact original values unless another program has replaced ours since.</summary>
    public bool TryDisable(out string message)
    {
        lock (_gate)
        {
            message = "";
            if (!_managed && !File.Exists(BackupPath)) return false;
            try
            {
                var backup = _managed && File.Exists(BackupPath)
                    ? JsonSerializer.Deserialize<Backup>(File.ReadAllText(BackupPath), JsonOptions)
                    : null;
                if (backup is not null && _managed)
                {
                    if (!StillOwns(_backend.Read(), backup))
                    {
                        _managed = false;
                        _pendingRollback = false;
                        _address = "";
                        TryDeleteBackup();
                        message = "检测到 Windows 系统代理已被其他程序修改，已保留新设置，未用旧备份覆盖。";
                        _log?.Warn(message);
                        return false;
                    }
                    _backend.Restore(backup.Original);
                    message = "已关闭 Tsubasa 系统代理，并恢复连接前的 Windows 设置。";
                }
                else
                {
                    // A partial earlier attempt left only the backup behind.
                    return TryRecoverPending(out message);
                }
                _managed = false;
                _pendingRollback = false;
                _address = "";
                _managedBypass = "";
                TryDeleteBackup();
                _log?.Info(message);
                return true;
            }
            catch (Exception ex)
            {
                _pendingRollback = File.Exists(BackupPath);
                message = $"恢复 Windows 系统代理失败：{ex.Message}。备份已保留，可重启应用后自动重试。";
                _log?.Error(message);
                return false;
            }
        }
    }

    /// <summary>
    /// Repairs anomalies left outside an active session: a pending backup is
    /// restored first; otherwise a loopback proxy on the client's local port
    /// range with no listening process is treated as stale and disabled.
    /// Other programs' live or remote proxy settings are never modified.
    /// </summary>
    public bool TryRepairStaleLocalProxy(out string message)
    {
        lock (_gate)
        {
            if (_managed)
            {
                message = "当前连接正在使用系统代理，未执行残留清理。";
                return false;
            }
            if (File.Exists(BackupPath)) return TryRecoverPending(out message);
            try
            {
                var current = _backend.Read();
                var enabled = current.ProxyEnable.Exists && current.ProxyEnable.Kind == "Dword" && current.ProxyEnable.Value == "1";
                var server = current.ProxyServer.Exists ? current.ProxyServer.Value ?? "" : "";
                if (!enabled || !IsDeadLoopbackProxy(server))
                {
                    message = "未发现残留或失效的本地系统代理。";
                    return false;
                }
                _backend.Restore(current with { ProxyEnable = new ProxyRegistryValue(true, "Dword", "0") });
                message = $"检测到失效的本地系统代理 {server}，已关闭系统代理开关并保留其他设置。";
                _log?.Warn(message);
                return true;
            }
            catch (Exception ex)
            {
                message = $"修复系统代理设置失败：{ex.Message}";
                _log?.Error(message);
                return false;
            }
        }
    }

    internal static bool IsDeadLoopbackProxy(string? proxyServer, IReadOnlyCollection<int>? activeListeners = null)
    {
        if (string.IsNullOrWhiteSpace(proxyServer)) return false;
        var listeners = activeListeners ?? IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
            .Where(endpoint => IPAddress.IsLoopback(endpoint.Address))
            .Select(endpoint => endpoint.Port)
            .ToHashSet();
        var ports = new List<int>();
        foreach (var rawToken in proxyServer.Split([';', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            var token = rawToken.Trim();
            if (token.Length == 0) continue;
            var equal = token.IndexOf('=');
            if (equal >= 0)
            {
                var scheme = token[..equal].Trim();
                if (!scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                    !scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
                token = token[(equal + 1)..].Trim();
            }
            if (!Uri.TryCreate("http://" + token, UriKind.Absolute, out var uri) || uri.Port <= 0) return false;
            var host = uri.Host.Trim('[', ']');
            if (!host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                !host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
                !host.Equals("::1", StringComparison.OrdinalIgnoreCase)) return false;
            if (uri.Port is < 1080 or > 1090) return false;
            ports.Add(uri.Port);
        }
        return ports.Count > 0 && ports.All(port => !listeners.Contains(port));
    }

    private bool StillOwns(SystemProxyRegistryState current, Backup backup) =>
        (current.ProxyEnable.Exists && current.ProxyEnable.Kind == "Dword" && current.ProxyEnable.Value == "1")
        && current.ProxyServer.Exists && current.ProxyServer.Kind == "String" && current.ProxyServer.Value == backup.ManagedServer
        && current.ProxyOverride.Exists && current.ProxyOverride.Kind == "String" && current.ProxyOverride.Value == backup.ManagedBypass
        && !current.AutoConfigUrl.Exists;

    private void WriteBackup(Backup backup)
    {
        var directory = Path.GetDirectoryName(BackupPath)!;
        Directory.CreateDirectory(directory);
        var temp = BackupPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(JsonSerializer.Serialize(backup, JsonOptions));
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, BackupPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private void TryDeleteBackup()
    {
        try { if (File.Exists(BackupPath)) File.Delete(BackupPath); } catch { }
    }
}
