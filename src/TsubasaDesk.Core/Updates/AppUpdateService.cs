using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TsubasaDesk.Core.Updates;

public sealed class AppUpdateException : Exception
{
    public AppUpdateException(string message) : base(message) { }
    public AppUpdateException(string message, Exception inner) : base(message, inner) { }
}

public sealed record AppReleaseInfo(
    string Version,
    string Tag,
    Uri ReleasePage,
    Uri ArchiveUri,
    Uri ChecksumUri,
    long ArchiveSizeBytes,
    string? ArchiveSha256,
    string Notes,
    DateTimeOffset? PublishedAt);

public sealed record AppUpdateCheck(Version CurrentVersion, Version LatestVersion, AppReleaseInfo? Update)
{
    public bool HasUpdate => Update is not null;
}

public sealed record AppUpdatePackage(
    Version Version,
    string StagingDirectory,
    string ExecutablePath,
    string Sha256);

public sealed record AppUpdateBackup(string Version, string Directory, DateTimeOffset CreatedAt);

public sealed record AppUpdaterRequest(
    string SourceDirectory,
    string TargetDirectory,
    string DataDirectory,
    int WaitProcessId,
    string RelaunchPath,
    string Mode,
    string? HelperDirectory);

/// <summary>
/// Checks official GitHub Releases for TsubasaDesk.exe itself, downloads and
/// verifies the self-contained ZIP, and stages it for a headless updater pass.
/// </summary>
public sealed class AppUpdateService : IDisposable
{
    public const string OfficialOwner = "zihaocx";
    public const string OfficialRepository = "tsubasa-desktop";
    public const string ArchiveAssetName = "TsubasaDesk-win-x64.zip";
    public const string ChecksumAssetName = "TsubasaDesk-win-x64.zip.sha256";
    public const string ApiUrl = "https://api.github.com/repos/zihaocx/tsubasa-desktop/releases/latest";
    private const long MaxMetadataBytes = 1024 * 1024;
    private const long MaxChecksumBytes = 8192;
    private const long MaxArchiveBytes = 300L * 1024 * 1024;
    private const long MaxExtractedBytes = 500L * 1024 * 1024;
    private const int MaxArchiveEntries = 300;
    private const int MaxRedirects = 6;
    private static readonly Regex ChecksumLine = new(@"^([0-9a-fA-F]{64})\s+\*?(.+?)\s*$", RegexOptions.Compiled);

    private readonly string _appDirectory;
    private readonly string _dataDirectory;
    private readonly Version _currentVersion;
    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private bool _disposed;

    public string AppDirectory => _appDirectory;
    public string DataDirectory => _dataDirectory;
    public Version CurrentVersion => _currentVersion;
    public string CurrentVersionText => _currentVersion.ToString(3);
    private string UpdateRoot => Path.Combine(_dataDirectory, "updates", "app");
    private string StagingRoot => Path.Combine(UpdateRoot, "staging");
    private string DownloadRoot => Path.Combine(UpdateRoot, "downloads");
    private string BackupMarkerPath => Path.Combine(UpdateRoot, "last-backup.json");

    public AppUpdateService(string appDirectory, string dataDirectory, Version? currentVersion = null, HttpClient? client = null)
    {
        _appDirectory = Path.GetFullPath(string.IsNullOrWhiteSpace(appDirectory) ? AppContext.BaseDirectory : appDirectory);
        _dataDirectory = Path.GetFullPath(dataDirectory ?? throw new ArgumentNullException(nameof(dataDirectory)));
        var raw = currentVersion ?? typeof(AppUpdateService).Assembly.GetName().Version ?? new Version(0, 0, 0);
        _currentVersion = NormalizeVersion(raw);
        if (client is not null)
        {
            _client = client;
            _ownsClient = false;
        }
        else
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
            _client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsClient = true;
        }
    }

    public static Version NormalizeVersion(Version version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return new Version(Math.Max(0, version.Major), Math.Max(0, version.Minor), Math.Max(0, version.Build));
    }

    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;
        var clean = text.Trim();
        if (clean.StartsWith('v') || clean.StartsWith('V')) clean = clean[1..];
        var cut = clean.IndexOfAny(['-', '+', ' ']);
        if (cut >= 0) clean = clean[..cut];
        if (!Version.TryParse(clean, out var parsed) || parsed.Major < 0 || parsed.Minor < 0) return false;
        version = NormalizeVersion(parsed);
        return true;
    }

    public async Task<AppUpdateCheck> CheckForUpdateAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        using var request = new HttpRequestMessage(HttpMethod.Get, ApiUrl);
        request.Headers.UserAgent.ParseAdd("TsubasaDesk-AppUpdater/1.0");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                throw new AppUpdateException(code switch
                {
                    403 => "GitHub 暂时限制了更新检查（403），请稍后重试。",
                    404 => "官方尚未发布可用的桌面程序版本（404）。",
                    _ => $"检查桌面程序更新失败：HTTP {code}。"
                });
            }
            var bytes = await ReadLimitedAsync(response, MaxMetadataBytes, "发布信息", timeout.Token);
            var json = Encoding.UTF8.GetString(bytes);
            return ParseLatestRelease(json, _currentVersion);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AppUpdateException("检查桌面程序更新超时，请稍后重试。");
        }
        catch (HttpRequestException ex)
        {
            throw new AppUpdateException("无法连接 GitHub 更新服务：" + ex.Message, ex);
        }
        catch (IOException ex)
        {
            throw new AppUpdateException("读取更新信息失败：" + ex.Message, ex);
        }
    }

    /// <summary>Parses a GitHub "latest release" response and validates asset locations.</summary>
    public static AppUpdateCheck ParseLatestRelease(string json, Version currentVersion)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new AppUpdateException("官方更新信息格式不正确。");
            if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
                throw new AppUpdateException("官方最新发布仍是草稿，稍后再试。");
            if (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True)
                throw new AppUpdateException("官方最新版本是预览版，本客户端只安装正式稳定版。");
            var tag = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String ? tagEl.GetString() ?? "" : "";
            if (!TryParseVersion(tag, out var latest)) throw new AppUpdateException($"无法识别最新 Release 的版本号「{tag}」。");
            var current = NormalizeVersion(currentVersion);
            if (latest <= current) return new AppUpdateCheck(current, latest, null);

            string? archiveUrl = null, checksumUrl = null;
            long archiveSize = 0, checksumSize = 0;
            string? archiveDigest = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object) continue;
                    var name = asset.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                    if (name is not (ArchiveAssetName or ChecksumAssetName)) continue;
                    var url = asset.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                    var size = asset.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var parsedSize) ? parsedSize : 0;
                    var digest = asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                    if (name == ArchiveAssetName)
                    {
                        archiveUrl = url;
                        archiveSize = size;
                        archiveDigest = digest;
                    }
                    else
                    {
                        checksumUrl = url;
                        checksumSize = size;
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(archiveUrl) || string.IsNullOrWhiteSpace(checksumUrl))
                throw new AppUpdateException("官方最新版本缺少 Windows 桌面更新包或校验文件。");
            if (archiveSize <= 0 || archiveSize > MaxArchiveBytes)
                throw new AppUpdateException("官方桌面更新包体积异常，已拒绝。");
            if (checksumSize <= 0 || checksumSize > MaxChecksumBytes)
                throw new AppUpdateException("官方校验文件体积异常，已拒绝。");
            var archiveUri = RequireDownloadUri(archiveUrl, tag, ArchiveAssetName);
            var checksumUri = RequireDownloadUri(checksumUrl, tag, ChecksumAssetName);
            var expectedDigest = TryParseAssetDigest(archiveDigest);
            var html = root.TryGetProperty("html_url", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
            var page = Uri.TryCreate(html, UriKind.Absolute, out var pageUri) && IsOfficialReleasePage(pageUri)
                ? pageUri
                : new Uri($"https://github.com/{OfficialOwner}/{OfficialRepository}/releases/tag/{Uri.EscapeDataString(tag)}");
            var notes = root.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String ? (body.GetString() ?? "").Trim() : "";
            if (notes.Length > 8000) notes = notes[..8000] + "…";
            DateTimeOffset? published = null;
            if (root.TryGetProperty("published_at", out var pub) && pub.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(pub.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var publishedAt))
                published = publishedAt;
            var release = new AppReleaseInfo(latest.ToString(3), tag, page, archiveUri, checksumUri, archiveSize, expectedDigest, notes, published);
            return new AppUpdateCheck(current, latest, release);
        }
        catch (JsonException ex)
        {
            throw new AppUpdateException("官方更新信息不是有效的 JSON。", ex);
        }
    }

    public async Task<AppUpdatePackage> PrepareAsync(AppUpdateCheck check, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(check);
        var release = check.Update ?? throw new AppUpdateException("当前已是最新版本，无需下载。");
        Directory.CreateDirectory(DownloadRoot);
        Directory.CreateDirectory(StagingRoot);
        var canonical = release.Version;
        var staging = Path.Combine(StagingRoot, canonical);
        var archivePath = Path.Combine(DownloadRoot, $"{ArchiveAssetName}.{canonical}.download");
        var partPath = archivePath + ".part";
        var success = false;
        try
        {
            progress?.Report(0.02);
            var checksumBytes = await DownloadSmallAsync(release.ChecksumUri, MaxChecksumBytes, "校验文件", cancellationToken);
            var expectedHash = FindChecksum(checksumBytes, ArchiveAssetName)
                ?? throw new AppUpdateException("官方校验文件格式无效或未包含桌面更新包。");
            if (!string.IsNullOrEmpty(release.ArchiveSha256) &&
                !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expectedHash), Convert.FromHexString(release.ArchiveSha256)))
                throw new AppUpdateException("官方校验文件与 GitHub 资产摘要不一致，已拒绝下载。");
            progress?.Report(0.06);

            TryDeleteFile(archivePath);
            TryDeleteFile(partPath);
            await DownloadArchiveAsync(release, partPath, expectedHash, progress, cancellationToken);
            File.Move(partPath, archivePath, overwrite: true);
            progress?.Report(0.80);

            TryDeleteDirectory(staging);
            Directory.CreateDirectory(staging);
            ExtractArchive(archivePath, staging, progress, cancellationToken);
            var stagedExe = Path.Combine(staging, "TsubasaDesk.exe");
            if (!File.Exists(stagedExe))
                throw new AppUpdateException("下载包中缺少 TsubasaDesk.exe，已拒绝安装。");
            var versionText = FileVersionInfo.GetVersionInfo(stagedExe).ProductVersion;
            if (!TryParseVersion(versionText, out var stagedVersion) || !stagedVersion.Equals(releaseVersion(release)))
                throw new AppUpdateException("下载包中的程序版本与发布版本不一致，未安装。");
            if (!File.Exists(Path.Combine(staging, "engine", "yamabiko.exe")))
                throw new AppUpdateException("下载包缺少 engine\\yamabiko.exe，未安装。");
            TryDeleteFile(archivePath);
            progress?.Report(1);
            success = true;
            return new AppUpdatePackage(releaseVersion(release), staging, stagedExe, expectedHash);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AppUpdateException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new AppUpdateException("无法下载或展开桌面更新：" + ex.Message, ex);
        }
        finally
        {
            TryDeleteFile(partPath);
            if (!success)
            {
                TryDeleteFile(archivePath);
                TryDeleteDirectory(staging);
            }
        }
    }

    /// <summary>Starts the staged new build in headless updater mode; the old app must then exit.</summary>
    public Process StartUpdater(AppUpdatePackage package)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(package);
        var staging = Path.GetFullPath(package.StagingDirectory);
        var stagingRoot = Path.GetFullPath(StagingRoot) + Path.DirectorySeparatorChar;
        if (!staging.StartsWith(stagingRoot, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(staging, "TsubasaDesk.exe")))
            throw new AppUpdateException("更新暂存目录无效，请重新下载。");
        var targetExe = Path.Combine(_appDirectory, "TsubasaDesk.exe");
        if (!File.Exists(targetExe)) throw new AppUpdateException("找不到当前安装的 TsubasaDesk.exe。");
        return LaunchUpdater(package.ExecutablePath, staging, staging, _appDirectory, "update", helperDirectory: null);
    }

    public AppUpdateBackup? GetPreviousBackup()
    {
        try
        {
            if (!File.Exists(BackupMarkerPath)) return null;
            var backup = JsonSerializer.Deserialize<AppUpdateBackup>(File.ReadAllText(BackupMarkerPath, Encoding.UTF8),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (backup is null || string.IsNullOrWhiteSpace(backup.Directory) ||
                !File.Exists(Path.Combine(backup.Directory, "TsubasaDesk.exe"))) return null;
            return backup;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Copies the running app to a temporary helper folder and starts restoring a backup.</summary>
    public Process StartRollback(AppUpdateBackup backup)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(backup);
        var backupDirectory = Path.GetFullPath(backup.Directory);
        if (!File.Exists(Path.Combine(backupDirectory, "TsubasaDesk.exe")))
            throw new AppUpdateException("上一版本的备份文件不完整，无法回滚。");
        var helperDirectory = Path.Combine(UpdateRoot, "helper");
        try
        {
            TryDeleteDirectory(helperDirectory);
            AppDirectoryInstaller.CopyDirectory(_appDirectory, helperDirectory, skipUserData: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AppUpdateException("无法准备回滚助手：" + ex.Message, ex);
        }
        var helperExe = Path.Combine(helperDirectory, "TsubasaDesk.exe");
        if (!File.Exists(helperExe))
        {
            TryDeleteDirectory(helperDirectory);
            throw new AppUpdateException("回滚助手缺少可执行文件。");
        }
        try
        {
            return LaunchUpdater(helperExe, helperDirectory, backupDirectory, _appDirectory, "rollback", helperDirectory);
        }
        catch
        {
            TryDeleteDirectory(helperDirectory);
            throw;
        }
    }

    private Process LaunchUpdater(string helperExe, string helperWorkingDirectory, string sourceDirectory,
        string targetDirectory, string mode, string? helperDirectory)
    {
        var targetExe = Path.Combine(targetDirectory, "TsubasaDesk.exe");
        var start = new ProcessStartInfo(helperExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = helperWorkingDirectory
        };
        start.ArgumentList.Add("--apply-update");
        start.ArgumentList.Add("--source");
        start.ArgumentList.Add(sourceDirectory);
        start.ArgumentList.Add("--target");
        start.ArgumentList.Add(targetDirectory);
        start.ArgumentList.Add("--data-dir");
        start.ArgumentList.Add(_dataDirectory);
        start.ArgumentList.Add("--wait-pid");
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--relaunch");
        start.ArgumentList.Add(targetExe);
        start.ArgumentList.Add("--mode");
        start.ArgumentList.Add(mode);
        if (!string.IsNullOrWhiteSpace(helperDirectory))
        {
            start.ArgumentList.Add("--helper-dir");
            start.ArgumentList.Add(helperDirectory);
        }
        try
        {
            return Process.Start(start) ?? throw new AppUpdateException("无法启动更新助手。");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new AppUpdateException("无法启动更新助手：" + ex.Message, ex);
        }
    }

    public static bool TryParseUpdaterArguments(IReadOnlyList<string> args, out AppUpdaterRequest request)
    {
        request = null!;
        if (args.Count == 0 || !args[0].Equals("--apply-update", StringComparison.OrdinalIgnoreCase)) return false;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < args.Count; i++)
        {
            var key = args[i];
            if (key is not ("--source" or "--target" or "--data-dir" or "--wait-pid" or "--relaunch" or "--mode" or "--helper-dir"))
                return false;
            if (i + 1 >= args.Count) return false;
            values[key] = args[++i];
        }
        if (!values.TryGetValue("--source", out var source) || !values.TryGetValue("--target", out var target) ||
            !values.TryGetValue("--data-dir", out var data) || !values.TryGetValue("--wait-pid", out var waitText) ||
            !values.TryGetValue("--relaunch", out var relaunch) || !int.TryParse(waitText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var waitPid))
            return false;
        try
        {
            request = new AppUpdaterRequest(Path.GetFullPath(source), Path.GetFullPath(target), Path.GetFullPath(data),
                waitPid, Path.GetFullPath(relaunch), values.GetValueOrDefault("--mode", "update"),
                values.TryGetValue("--helper-dir", out var helper) ? Path.GetFullPath(helper) : null);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Headless updater entry point. Returns process exit code; never opens a window.</summary>
    public static async Task<int> RunUpdaterAsync(AppUpdaterRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var logDirectory = Path.Combine(request.DataDirectory, "updates", "app", "logs");
        var logPath = Path.Combine(logDirectory, $"updater-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        void Log(string message)
        {
            try
            {
                Directory.CreateDirectory(logDirectory);
                File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}");
            }
            catch { }
        }
        var success = false;
        try
        {
            Log($"updater start mode={request.Mode} source={request.SourceDirectory} target={request.TargetDirectory}");
            if (!Directory.Exists(request.SourceDirectory) || !File.Exists(Path.Combine(request.SourceDirectory, "TsubasaDesk.exe")))
                throw new AppUpdateException("更新源目录不完整。");
            if (!Directory.Exists(request.TargetDirectory) || !File.Exists(Path.Combine(request.TargetDirectory, "TsubasaDesk.exe")))
                throw new AppUpdateException("目标安装目录不完整。");
            if (request.WaitProcessId > 0)
            {
                try
                {
                    using var oldProcess = Process.GetProcessById(request.WaitProcessId);
                    using var waitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    await oldProcess.WaitForExitAsync(waitTimeout.Token);
                    Log("old process exited");
                }
                catch (ArgumentException) { Log("old process already exited"); }
                catch (OperationCanceledException) { throw new AppUpdateException("等待旧程序退出超时，未修改任何文件。"); }
            }
            await Task.Delay(350);
            var oldVersionText = GetProductVersion(Path.Combine(request.TargetDirectory, "TsubasaDesk.exe")) ?? "unknown";
            var backupRoot = Path.Combine(request.DataDirectory, "updates", "app", "backups");
            var safeVersion = Regex.Replace(oldVersionText, "[^0-9A-Za-z._-]", "_");
            var backupDirectory = Path.Combine(backupRoot, $"{safeVersion}-{DateTime.Now:yyyyMMdd-HHmmss}");
            var suffix = 1;
            while (Directory.Exists(backupDirectory)) backupDirectory = Path.Combine(backupRoot, $"{safeVersion}-{DateTime.Now:yyyyMMdd-HHmmss}-{suffix++}");
            AppDirectoryInstaller.ApplyDirectory(request.SourceDirectory, request.TargetDirectory, backupDirectory);
            Log($"applied files; backup={backupDirectory}");
            var marker = new AppUpdateBackup(oldVersionText, backupDirectory, DateTimeOffset.Now);
            WriteBackupMarker(request.DataDirectory, marker);
            var relaunchExe = File.Exists(request.RelaunchPath) ? request.RelaunchPath : Path.Combine(request.TargetDirectory, "TsubasaDesk.exe");
            Process.Start(new ProcessStartInfo(relaunchExe) { WorkingDirectory = request.TargetDirectory, UseShellExecute = true });
            Log($"relaunched {relaunchExe}");
            success = true;
            ScheduleHelperCleanup(request);
            return 0;
        }
        catch (Exception ex)
        {
            Log("FAILED: " + ex);
            try
            {
                var fallbackExe = File.Exists(request.RelaunchPath) ? request.RelaunchPath : Path.Combine(request.TargetDirectory, "TsubasaDesk.exe");
                if (File.Exists(fallbackExe))
                    Process.Start(new ProcessStartInfo(fallbackExe) { WorkingDirectory = request.TargetDirectory, UseShellExecute = true });
            }
            catch { }
            return 1;
        }
        finally
        {
            if (!success) Log("updater finished with error");
        }
    }

    public static AppUpdateBackup? ReadBackupMarker(string dataDirectory)
    {
        try
        {
            var path = Path.Combine(dataDirectory, "updates", "app", "last-backup.json");
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<AppUpdateBackup>(File.ReadAllText(path, Encoding.UTF8),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch { return null; }
    }

    private static void WriteBackupMarker(string dataDirectory, AppUpdateBackup marker)
    {
        try
        {
            var root = Path.Combine(dataDirectory, "updates", "app");
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "last-backup.json");
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(marker), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void ScheduleHelperCleanup(AppUpdaterRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.HelperDirectory)) return;
        try
        {
            var helper = Path.GetFullPath(request.HelperDirectory);
            var root = Path.GetFullPath(Path.Combine(request.DataDirectory, "updates", "app")) + Path.DirectorySeparatorChar;
            if (!helper.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(helper)) return;
            var script = $"/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{helper.Replace("\"", "")}\"";
            Process.Start(new ProcessStartInfo("cmd.exe", script)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WorkingDirectory = request.TargetDirectory
            });
        }
        catch { }
    }

    /// <summary>Removes downloaded archives, staging, and helper copies after a restart. Keeps backups.</summary>
    public static void CleanupTransientFiles(string dataDirectory)
    {
        try
        {
            var root = Path.Combine(dataDirectory, "updates", "app");
            TryDeleteDirectory(Path.Combine(root, "staging"));
            TryDeleteDirectory(Path.Combine(root, "downloads"));
            TryDeleteDirectory(Path.Combine(root, "helper"));
        }
        catch { }
    }

    private static string? GetProductVersion(string exePath)
    {
        try { return FileVersionInfo.GetVersionInfo(exePath).ProductVersion; }
        catch { return null; }
    }

    private static Version releaseVersion(AppReleaseInfo release) =>
        TryParseVersion(release.Version, out var version) ? version : new Version(0, 0, 0);

    private async Task<byte[]> DownloadSmallAsync(Uri uri, long limit, string label, CancellationToken cancellationToken)
    {
        using var response = await SendWithRedirectsAsync(uri, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new AppUpdateException($"下载{label}失败：HTTP {(int)response.StatusCode}。");
        return await ReadLimitedAsync(response, limit, label, cancellationToken);
    }

    private async Task DownloadArchiveAsync(AppReleaseInfo release, string partPath, string expectedHash,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        using var response = await SendWithRedirectsAsync(release.ArchiveUri, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new AppUpdateException($"下载桌面更新包失败：HTTP {(int)response.StatusCode}。");
        var declared = response.Content.Headers.ContentLength;
        if (declared.HasValue && (declared.Value <= 0 || declared.Value > MaxArchiveBytes))
            throw new AppUpdateException("桌面更新包体积异常，已拒绝下载。");
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            total += read;
            if (total > MaxArchiveBytes || total > release.ArchiveSizeBytes)
                throw new AppUpdateException("桌面更新包超过预期体积，已中止下载。");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            hash.AppendData(buffer, 0, read);
            progress?.Report(0.06 + 0.70 * total / Math.Max(release.ArchiveSizeBytes, total));
        }
        await output.FlushAsync(cancellationToken);
        if (total != release.ArchiveSizeBytes)
            throw new AppUpdateException("桌面更新包下载不完整，请稍后重试。");
        var actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actual), Convert.FromHexString(expectedHash)))
            throw new AppUpdateException("桌面更新包 SHA-256 校验失败，未安装任何更改。");
    }

    private static void ExtractArchive(string archivePath, string staging, IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count == 0 || archive.Entries.Count > MaxArchiveEntries)
            throw new AppUpdateException("桌面更新包文件数量异常，已拒绝。");
        var stagingRoot = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalExpected = Math.Max(1L, archive.Entries.Sum(e => Math.Max(0, e.Length)));
        long extracted = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            if (name.EndsWith('/')) continue;
            if (name.Length == 0 || name.StartsWith('/') || name.Contains(':') ||
                name.Split('/').Any(part => part.Length == 0 || part == "." || part == ".."))
                throw new AppUpdateException("桌面更新包包含不安全的文件路径，已拒绝。");
            if (!seen.Add(name)) throw new AppUpdateException("桌面更新包包含重复文件，已拒绝。");
            if (entry.Length < 0 || entry.Length > MaxArchiveBytes || extracted + entry.Length > MaxExtractedBytes)
                throw new AppUpdateException("桌面更新包解压体积异常，已拒绝。");
            var destination = Path.GetFullPath(Path.Combine(staging, name.Replace('/', Path.DirectorySeparatorChar)));
            if (!destination.StartsWith(stagingRoot, StringComparison.OrdinalIgnoreCase))
                throw new AppUpdateException("桌面更新包包含越界文件路径，已拒绝。");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var source = entry.Open();
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buffer = new byte[81920];
            long copied = 0;
            while (true)
            {
                var read = source.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                copied += read;
                if (copied > entry.Length || extracted + copied > MaxExtractedBytes)
                    throw new AppUpdateException("桌面更新包文件超出声明大小，已拒绝。");
                output.Write(buffer, 0, read);
            }
            if (copied != entry.Length) throw new AppUpdateException("桌面更新包文件长度不一致，已拒绝。");
            extracted += copied;
            progress?.Report(0.80 + 0.18 * Math.Clamp(extracted / (double)totalExpected, 0, 1));
        }
    }

    private async Task<HttpResponseMessage> SendWithRedirectsAsync(Uri initial, CancellationToken cancellationToken)
    {
        var current = RequireDownloadHost(initial);
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd("TsubasaDesk-AppUpdater/1.0");
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null || hop == MaxRedirects)
                    throw new AppUpdateException("下载重定向无效或次数过多。");
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (!IsAllowedRedirectHost(next))
                    throw new AppUpdateException("下载被重定向到非官方域，已停止。");
                current = next;
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                response.Dispose();
                throw new AppUpdateException($"下载更新文件失败：HTTP {code}。");
            }
            return response;
        }
        throw new AppUpdateException("下载重定向次数过多。");
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, long limit, string label,
        CancellationToken cancellationToken)
    {
        var declared = response.Content.Headers.ContentLength;
        if (declared.HasValue && declared.Value > limit) throw new AppUpdateException($"{label}超过允许的大小。");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0) break;
            if (buffer.Length + read > limit) throw new AppUpdateException($"{label}超过允许的大小。");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static string? FindChecksum(byte[] data, string archiveName)
    {
        var text = Encoding.UTF8.GetString(data).TrimStart('\uFEFF');
        foreach (var rawLine in text.Split('\n'))
        {
            var match = ChecksumLine.Match(rawLine.TrimEnd('\r'));
            if (!match.Success) continue;
            if (!Path.GetFileName(match.Groups[2].Value.Trim()).Equals(archiveName, StringComparison.Ordinal)) continue;
            return match.Groups[1].Value.ToLowerInvariant();
        }
        return null;
    }

    private static string? TryParseAssetDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return null;
        const string prefix = "sha256:";
        if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var hash = digest[prefix.Length..].Trim().ToLowerInvariant();
        return Regex.IsMatch(hash, "^[0-9a-f]{64}$") ? hash : null;
    }

    private static Uri RequireDownloadUri(string rawUrl, string tag, string assetName)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo) ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.Equals($"/{OfficialOwner}/{OfficialRepository}/releases/download/{tag}/{assetName}", StringComparison.OrdinalIgnoreCase))
            throw new AppUpdateException("官方更新包下载地址不在允许的官方路径，已拒绝。");
        return uri;
    }

    private static Uri RequireDownloadHost(Uri uri)
    {
        if (!IsAllowedRedirectHost(uri))
            throw new AppUpdateException("更新下载地址不是官方 HTTPS 域，已拒绝。");
        return uri;
    }

    private static bool IsAllowedRedirectHost(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            return uri.AbsolutePath.StartsWith($"/{OfficialOwner}/{OfficialRepository}/releases/", StringComparison.OrdinalIgnoreCase);
        return uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsOfficialReleasePage(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) &&
        uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith($"/{OfficialOwner}/{OfficialRepository}/releases", StringComparison.OrdinalIgnoreCase);

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsClient) _client.Dispose();
    }
}

/// <summary>
/// File-level self-update copy with backup and automatic rollback on copy failure.
/// Local user data possibly stored inside the install folder is never touched.
/// </summary>
public static class AppDirectoryInstaller
{
    public static string ApplyDirectory(string sourceDirectory, string targetDirectory, string backupDirectory)
    {
        var source = Path.GetFullPath(sourceDirectory);
        var target = Path.GetFullPath(targetDirectory);
        var backup = Path.GetFullPath(backupDirectory);
        if (!File.Exists(Path.Combine(source, "TsubasaDesk.exe"))) throw new IOException("更新源目录缺少 TsubasaDesk.exe。");
        if (!Directory.Exists(target)) throw new DirectoryNotFoundException("找不到目标安装目录。");
        if (Directory.Exists(backup) || File.Exists(backup)) throw new IOException("备份目录已存在，未修改任何文件。");
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CopyDirectory(target, backup, existing, skipUserData: true);
        var added = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                if (IsUserDataRelative(relative)) continue;
                var destination = Path.Combine(target, relative);
                if (!File.Exists(destination)) added.Add(destination);
                CopyFileOverwrite(file, destination);
            }
            return backup;
        }
        catch (Exception ex)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(backup, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(backup, file);
                    CopyFileOverwrite(file, Path.Combine(target, relative));
                }
                foreach (var addedFile in added)
                {
                    try { if (File.Exists(addedFile)) File.Delete(addedFile); } catch { }
                }
            }
            catch (Exception rollbackError)
            {
                throw new IOException($"应用更新失败，且回滚旧版本未完成：{ex.Message}；回滚错误：{rollbackError.Message}", ex);
            }
            throw new IOException("应用更新文件时失败，已回滚旧版本：" + ex.Message, ex);
        }
    }

    public static void CopyDirectory(string sourceDirectory, string destinationDirectory,
        ISet<string>? copiedRelativePaths = null, bool skipUserData = false)
    {
        var source = Path.GetFullPath(sourceDirectory);
        var destination = Path.GetFullPath(destinationDirectory);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException("源目录不存在。");
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (skipUserData && IsUserDataRelative(relative)) continue;
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            CopyFileOverwrite(file, target);
            copiedRelativePaths?.Add(relative);
        }
    }

    private static bool IsUserDataRelative(string relative)
    {
        var normalized = relative.Replace('\\', '/');
        return normalized.Equals("UserData", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("UserData/", StringComparison.OrdinalIgnoreCase);
    }

    private static void CopyFileOverwrite(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination))
        {
            try { File.SetAttributes(destination, FileAttributes.Normal); } catch { }
        }
        File.Copy(source, destination, overwrite: true);
    }
}
