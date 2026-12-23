using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TsubasaDesk.Core.Updates;

public sealed class EngineUpdateException : Exception
{
    public EngineUpdateException(string message) : base(message) { }
    public EngineUpdateException(string message, Exception inner) : base(message, inner) { }
}

public sealed record EngineReleaseAsset(string Name, Uri DownloadUri, long SizeBytes, string? Sha256);

public sealed record EngineRelease(
    EngineVersion Version,
    DateTimeOffset? PublishedAt,
    Uri PageUri,
    string Notes,
    EngineReleaseAsset Archive,
    EngineReleaseAsset Checksums);

public sealed record EngineUpdateCheck(
    EngineVersion CurrentVersion,
    EngineVersion LatestVersion,
    bool HasUpdate,
    EngineRelease Release);

public sealed record EngineUpdatePackage(
    EngineVersion Version,
    string Directory,
    IReadOnlyList<string> Files,
    string ArchiveSha256,
    long DownloadedBytes);

public sealed record EngineActivationResult(
    EngineVersion Version,
    EngineVersion? PreviousVersion,
    bool AlreadyActive);

/// <summary>
/// Checks the fixed official Yamabiko release feed and prepares Windows
/// archives in a private staging directory. Downloading never modifies the
/// active engine; <see cref="ActivateAsync"/> switches version directories only
/// after the caller has stopped the running core.
/// </summary>
public sealed class EngineUpdateService : IDisposable
{
    private const string OfficialOwner = "AFK-in-RL";
    private const string OfficialRepository = "yamabiko";
    private const string ApiAddress = "https://api.github.com/repos/" + OfficialOwner + "/" + OfficialRepository + "/releases/latest";
    private const string ReleasesPageAddress = "https://github.com/" + OfficialOwner + "/" + OfficialRepository + "/releases";
    private const long MaxMetadataBytes = 2 * 1024 * 1024;
    private const long MaxChecksumsBytes = 128 * 1024;
    private const long MaxArchiveBytes = 128L * 1024 * 1024;
    private const long MaxExecutableBytes = 40L * 1024 * 1024;
    private const int MaxRedirects = 5;
    private const string ActivePointer = "active.txt";
    private const string PreviousPointer = "previous.txt";
    private const string BundledMarker = "bundled";

    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    };

    // Only these top-level payload files are copied out of the official
    // archive. The upstream GUI, docs site and Flutter runtime are not needed.
    private static readonly Dictionary<string, long> AllowedPayload = new(StringComparer.Ordinal)
    {
        ["yamabiko.exe"] = MaxExecutableBytes,
        ["wintun.dll"] = 8L * 1024 * 1024,
        ["LICENSE"] = 1024L * 1024,
        ["NOTICE"] = 512L * 1024,
        ["THIRD-PARTY-LICENSES.txt"] = 2L * 1024 * 1024,
        ["README.md"] = 2L * 1024 * 1024,
        ["CHANGELOG.md"] = 2L * 1024 * 1024
    };
    private static readonly string[] RequiredPayload = ["yamabiko.exe", "wintun.dll"];
    private static readonly Regex ChecksumLine = new(
        @"^([0-9a-fA-F]{64}) [ *](.+)$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly string _appDirectory;
    private readonly string _engineDirectory;
    private readonly string _stateDirectory;
    private readonly string _downloadDirectory;
    private readonly string _preparedDirectory;
    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly Func<string, CancellationToken, Task<EngineVersion?>> _probe;
    private bool _disposed;

    public EngineUpdateService(string appDirectory, string dataDirectory, HttpClient? client = null,
        Func<string, CancellationToken, Task<EngineVersion?>>? versionProbe = null)
    {
        if (string.IsNullOrWhiteSpace(appDirectory)) throw new ArgumentException("应用目录不能为空。", nameof(appDirectory));
        if (string.IsNullOrWhiteSpace(dataDirectory)) throw new ArgumentException("数据目录不能为空。", nameof(dataDirectory));
        _appDirectory = Path.GetFullPath(appDirectory);
        _engineDirectory = Path.Combine(_appDirectory, "engine");
        _stateDirectory = Path.Combine(Path.GetFullPath(dataDirectory), "updates", "engine");
        _downloadDirectory = Path.Combine(_stateDirectory, "downloads");
        _preparedDirectory = Path.Combine(_stateDirectory, "prepared");
        _ownsClient = client is null;
        _client = client ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(12)
        })
        { Timeout = TimeSpan.FromMinutes(2) };
        var appVersion = typeof(EngineUpdateService).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        _client.DefaultRequestHeaders.UserAgent.ParseAdd($"TsubasaDesk/{appVersion}-engine-updater");
        _probe = versionProbe ?? ProbeExecutableAsync;
    }

    public string EngineDirectory => _engineDirectory;
    public string StateDirectory => _stateDirectory;

    /// <summary>
    /// Returns the version-selected managed binary when one is installed,
    /// otherwise the engine bundled beside the application.
    /// </summary>
    public string ResolveInstalledBinary()
    {
        var selected = ReadManagedVersion(ActivePointer);
        if (selected is not null)
        {
            var candidate = Path.Combine(VersionsDirectory, selected.Canonical, "yamabiko.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return Path.Combine(_engineDirectory, "yamabiko.exe");
    }

    public bool CanRollback()
    {
        var previous = ReadPointerText(PreviousPointer);
        var active = ReadPointerText(ActivePointer) ?? BundledMarker;
        return previous is not null
            && !previous.Equals(active, StringComparison.Ordinal)
            && IsUsablePointer(previous)
            && IsUsablePointer(active);
    }

    public Task<EngineVersion?> GetInstalledVersionAsync(CancellationToken cancellationToken = default)
        => _probe(ResolveInstalledBinary(), cancellationToken);

    public async Task<EngineUpdateCheck> CheckForUpdateAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var current = await GetInstalledVersionAsync(cancellationToken)
            ?? throw new EngineUpdateException("无法读取当前连接核心的版本，请确认安装文件完整。");

        var api = RequireOfficialUri(new Uri(ApiAddress));
        using var response = await SendWithRedirectsAsync(api, cancellationToken);
        var bytes = await ReadResponseLimitedAsync(response, MaxMetadataBytes, "版本信息", cancellationToken);
        EngineVersion latest;
        DateTimeOffset? publishedAt;
        Uri page;
        string notes;
        EngineReleaseAsset? archive = null;
        EngineReleaseAsset? checksums = null;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new EngineUpdateException("官方版本信息格式无效。");
            if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True
                || root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True)
                throw new EngineUpdateException("官方最新发布仍为预发布草稿，已跳过。");
            if (!root.TryGetProperty("tag_name", out var tagElement) || tagElement.ValueKind != JsonValueKind.String
                || !EngineVersion.TryParse(tagElement.GetString(), out var parsedVersion))
                throw new EngineUpdateException("官方发布中缺少可识别的版本号。");
            latest = parsedVersion!;

            publishedAt = root.TryGetProperty("published_at", out var publishedElement)
                && publishedElement.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(publishedElement.GetString(), out var published)
                ? published : null;
            var html = root.TryGetProperty("html_url", out var pageElement) && pageElement.ValueKind == JsonValueKind.String
                ? pageElement.GetString() : null;
            if (!Uri.TryCreate(html, UriKind.Absolute, out var candidatePage) || !IsOfficialReleasePage(candidatePage))
                candidatePage = new Uri(ReleasesPageAddress);
            page = candidatePage;
            notes = root.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String
                ? LimitText(body.GetString(), 800) : "";

            var archiveName = $"yamabiko-{latest.Canonical}-windows-amd64.zip";
            var sumsName = $"SHA256SUMS-{latest.Canonical}";
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                throw new EngineUpdateException("官方发布中缺少 Windows 核心包。");
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object
                    || !asset.TryGetProperty("name", out var nameElement)
                    || !asset.TryGetProperty("browser_download_url", out var urlElement)) continue;
                var name = nameElement.GetString();
                if (name != archiveName && name != sumsName) continue;
                if (urlElement.ValueKind != JsonValueKind.String
                    || !Uri.TryCreate(urlElement.GetString(), UriKind.Absolute, out var uri)
                    || !IsOfficialDownloadUri(uri, latest.Canonical, name))
                    throw new EngineUpdateException("官方资产下载地址不在受信任的域内。");
                var size = asset.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var parsedSize)
                    ? parsedSize : 0;
                var digest = asset.TryGetProperty("digest", out var digestElement) && digestElement.ValueKind == JsonValueKind.String
                    ? digestElement.GetString() : null;
                string? sha = null;
                if (!string.IsNullOrWhiteSpace(digest) && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                {
                    sha = digest["sha256:".Length..].Trim().ToLowerInvariant();
                    if (!IsSha256(sha)) throw new EngineUpdateException("官方资产摘要格式无效。");
                }
                var built = new EngineReleaseAsset(name, uri, size, sha);
                if (name == archiveName) archive = built; else checksums = built;
            }
        }
        catch (JsonException ex)
        {
            throw new EngineUpdateException("无法解析官方版本信息。", ex);
        }

        if (archive is null || checksums is null)
            throw new EngineUpdateException($"官方发布 v{latest.Canonical} 缺少 Windows 核心包或 SHA-256 校验文件。");
        if (archive.SizeBytes <= 0 || archive.SizeBytes > MaxArchiveBytes)
            throw new EngineUpdateException("官方核心包大小超出允许范围。");
        if (checksums.SizeBytes <= 0 || checksums.SizeBytes > MaxChecksumsBytes)
            throw new EngineUpdateException("官方校验文件大小超出允许范围。");

        var release = new EngineRelease(latest, publishedAt, page, notes, archive, checksums);
        return new EngineUpdateCheck(current, latest, latest > current, release);
    }

    /// <summary>
    /// Downloads and verifies the official archive without touching the active
    /// engine. The prepared payload remains private to the application data
    /// directory until installed or superseded.
    /// </summary>
    public async Task<EngineUpdatePackage> PrepareAsync(EngineUpdateCheck check, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(check);
        if (!check.HasUpdate)
            throw new EngineUpdateException("当前连接核心已是最新版本，无需下载更新。");
        var release = check.Release;
        var version = release.Version;
        if (!EngineVersion.TryParse(version.Canonical, out var canonical) || !canonical!.Equals(version))
            throw new EngineUpdateException("更新版本号无效。");
        if (release.Archive.SizeBytes <= 0 || release.Archive.SizeBytes > MaxArchiveBytes
            || release.Checksums.SizeBytes <= 0 || release.Checksums.SizeBytes > MaxChecksumsBytes)
            throw new EngineUpdateException("官方更新包或校验文件大小超出允许范围。");
        var expectedRoot = $"yamabiko-{version.Canonical}-windows-amd64";
        if (release.Archive.Name != expectedRoot + ".zip"
            || release.Checksums.Name != $"SHA256SUMS-{version.Canonical}"
            || !IsOfficialDownloadUri(release.Archive.DownloadUri, version.Canonical, release.Archive.Name)
            || !IsOfficialDownloadUri(release.Checksums.DownloadUri, version.Canonical, release.Checksums.Name))
            throw new EngineUpdateException("更新包与版本不匹配。");

        Directory.CreateDirectory(_downloadDirectory);
        Directory.CreateDirectory(_preparedDirectory);
        progress?.Report(0);

        byte[] sumsBytes;
        using (var sumsResponse = await SendWithRedirectsAsync(release.Checksums.DownloadUri, cancellationToken))
            sumsBytes = await ReadResponseLimitedAsync(sumsResponse, MaxChecksumsBytes, "SHA-256 校验文件", cancellationToken);
        var expectedHash = FindArchiveChecksum(sumsBytes, release.Archive.Name)
            ?? throw new EngineUpdateException("官方校验文件中没有该 Windows 核心包的条目。");
        if (release.Archive.Sha256 is { } signedDigest)
        {
            if (!IsSha256(signedDigest))
                throw new EngineUpdateException("官方资产摘要格式无效，已停止更新。");
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expectedHash), Convert.FromHexString(signedDigest)))
                throw new EngineUpdateException("官方校验文件与发布摘要不一致，已停止更新。");
        }

        var archivePath = Path.Combine(_downloadDirectory, $"{expectedRoot}-{Guid.NewGuid():N}.zip.part");
        var attemptDirectory = Path.Combine(_preparedDirectory, Guid.NewGuid().ToString("N"));
        var success = false;
        try
        {
            string downloadedHash;
            long total;
            using (var archiveResponse = await SendWithRedirectsAsync(release.Archive.DownloadUri, cancellationToken))
            {
                var length = archiveResponse.Content.Headers.ContentLength;
                if (length is > MaxArchiveBytes or 0)
                    throw new EngineUpdateException("下载的核心包大小异常。");
                if (length.HasValue && length.Value != release.Archive.SizeBytes)
                    throw new EngineUpdateException("下载的核心包大小与官方发布信息不一致。");
                Directory.CreateDirectory(_downloadDirectory);
                total = 0;
                using var hashing = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var part = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    await using var input = await archiveResponse.Content.ReadAsStreamAsync(cancellationToken);
                    var buffer = new byte[81920];
                    while (true)
                    {
                        var read = await input.ReadAsync(buffer, cancellationToken);
                        if (read == 0) break;
                        total += read;
                        if (total > MaxArchiveBytes)
                            throw new EngineUpdateException("核心包超过允许的最大体积，已中止下载。");
                        await part.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        hashing.AppendData(buffer, 0, read);
                        progress?.Report(0.75 * total / Math.Max(release.Archive.SizeBytes, total));
                    }
                    await part.FlushAsync(cancellationToken);
                }
                downloadedHash = Convert.ToHexString(hashing.GetHashAndReset()).ToLowerInvariant();
            }
            if (total != release.Archive.SizeBytes)
                throw new EngineUpdateException("核心包下载不完整，请稍后重试。");
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(downloadedHash), Convert.FromHexString(expectedHash)))
                throw new EngineUpdateException("核心包 SHA-256 校验失败，未安装任何更改。");
            progress?.Report(0.82);

            var files = ExtractPayload(archivePath, attemptDirectory, expectedRoot, progress, cancellationToken);
            var stagedExe = Path.Combine(attemptDirectory, "yamabiko.exe");
            var actualVersion = await _probe(stagedExe, cancellationToken);
            if (actualVersion is null || !actualVersion.Equals(version))
                throw new EngineUpdateException("下载包中的核心版本与官方版本号不一致，未安装任何更改。");
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(1);
            success = true;
            return new EngineUpdatePackage(version, attemptDirectory, files, downloadedHash, total);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new EngineUpdateException("无法下载或展开核心更新：" + ex.Message, ex);
        }
        finally
        {
            TryDeleteFile(archivePath);
            if (!success) TryDeleteDirectory(attemptDirectory);
        }
    }

    /// <summary>
    /// Installs a verified package into engine/versions/&lt;version&gt; and
    /// switches the selection pointer. The caller must stop the core first.
    /// </summary>
    public async Task<EngineActivationResult> ActivateAsync(EngineUpdatePackage package, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(package);
        cancellationToken.ThrowIfCancellationRequested();
        if (!EngineVersion.TryParse(package.Version.Canonical, out var version) || !version!.Equals(package.Version))
            throw new EngineUpdateException("更新包版本号无效。");
        var packageDirectory = Path.GetFullPath(package.Directory);
        var preparedRoot = Path.GetFullPath(_preparedDirectory) + Path.DirectorySeparatorChar;
        if (!packageDirectory.StartsWith(preparedRoot, StringComparison.OrdinalIgnoreCase))
            throw new EngineUpdateException("更新包不在客户端准备的临时目录中。");
        foreach (var required in RequiredPayload)
            if (!File.Exists(Path.Combine(packageDirectory, required)))
                throw new EngineUpdateException($"更新包缺少必要文件 {required}。");

        var versions = VersionsDirectory;
        Directory.CreateDirectory(versions);
        var targetDirectory = Path.Combine(versions, version.Canonical);
        var active = ReadManagedVersion(ActivePointer);
        if (active is not null && active.Equals(version) && Directory.Exists(targetDirectory)
            && await _probe(Path.Combine(targetDirectory, "yamabiko.exe"), cancellationToken) is { } already
            && already.Equals(version))
        {
            TryDeleteDirectory(packageDirectory);
            return new EngineActivationResult(version, ReadManagedVersion(PreviousPointer), true);
        }

        var staging = Path.Combine(versions, ".staging-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(staging);
            foreach (var file in package.Files)
            {
                if (!AllowedPayload.ContainsKey(file)) continue;
                var source = Path.Combine(packageDirectory, file);
                if (File.Exists(source)) File.Copy(source, Path.Combine(staging, file), overwrite: false);
            }
            var stagedExe = Path.Combine(staging, "yamabiko.exe");
            if (await _probe(stagedExe, cancellationToken) is not { } stagedVersion || !stagedVersion.Equals(version))
                throw new EngineUpdateException("更新核心校验失败，未切换版本。");
            if (Directory.Exists(targetDirectory)) Directory.Delete(targetDirectory, recursive: true);
            Directory.Move(staging, targetDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new EngineUpdateException("无法安装核心更新：" + ex.Message, ex);
        }
        finally
        {
            if (Directory.Exists(staging)) TryDeleteDirectory(staging);
        }

        try
        {
            var installedExe = Path.Combine(targetDirectory, "yamabiko.exe");
            if (await _probe(installedExe, cancellationToken) is not { } installedVersion || !installedVersion.Equals(version))
            {
                TryDeleteDirectory(targetDirectory);
                throw new EngineUpdateException("安装后的核心校验失败，原版本保持不变。");
            }
            var previous = active is not null && !active.Equals(version) ? active.Canonical : BundledMarker;
            WritePointer(PreviousPointer, previous);
            WritePointer(ActivePointer, version.Canonical);
            TryDeleteDirectory(packageDirectory);
            return new EngineActivationResult(version, previous == BundledMarker ? null : active, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new EngineUpdateException("无法保存核心版本选择：" + ex.Message, ex);
        }
    }

    public async Task<EngineActivationResult> RollbackAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        var activeMarker = ReadPointerText(ActivePointer) ?? BundledMarker;
        var previousMarker = ReadPointerText(PreviousPointer);
        if (previousMarker is null || previousMarker.Equals(activeMarker, StringComparison.Ordinal))
            throw new EngineUpdateException("没有可回滚的已安装核心版本。");
        var active = await ProbePointerAsync(activeMarker, cancellationToken);
        if (active is null)
            throw new EngineUpdateException("无法校验当前连接核心的版本，未执行回滚。");
        var previous = await ProbePointerAsync(previousMarker, cancellationToken);
        if (previous is null)
            throw new EngineUpdateException("回滚目标文件缺失、版本无效或校验失败，未切换版本。");
        if (previous.Equals(active))
            throw new EngineUpdateException($"回滚目标与当前核心同为 v{active.Canonical}，无需切换。");
        try
        {
            WritePointer(PreviousPointer, activeMarker);
            WritePointer(ActivePointer, previousMarker);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new EngineUpdateException("无法保存回滚选择：" + ex.Message, ex);
        }
        return new EngineActivationResult(previous, active, false);
    }

    private string VersionsDirectory => Path.Combine(_engineDirectory, "versions");

    private string? ReadPointerText(string pointerName)
    {
        try
        {
            var path = Path.Combine(_engineDirectory, pointerName);
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private EngineVersion? ReadManagedVersion(string pointerName)
    {
        var text = ReadPointerText(pointerName);
        if (text is null || text == BundledMarker) return null;
        return EngineVersion.TryParse(text, out var version) && version!.Canonical.Equals(text, StringComparison.Ordinal)
            ? version : null;
    }

    private bool IsUsablePointer(string marker)
    {
        if (marker == BundledMarker) return File.Exists(Path.Combine(_engineDirectory, "yamabiko.exe"));
        return EngineVersion.TryParse(marker, out var version)
            && version!.Canonical.Equals(marker, StringComparison.Ordinal)
            && File.Exists(Path.Combine(VersionsDirectory, marker, "yamabiko.exe"));
    }

    private async Task<EngineVersion?> ProbePointerAsync(string marker, CancellationToken cancellationToken)
    {
        if (marker == BundledMarker)
        {
            var bundled = Path.Combine(_engineDirectory, "yamabiko.exe");
            return File.Exists(bundled) ? await _probe(bundled, cancellationToken) : null;
        }
        if (!EngineVersion.TryParse(marker, out var expected) || !expected!.Canonical.Equals(marker, StringComparison.Ordinal))
            return null;
        var executable = Path.Combine(VersionsDirectory, marker, "yamabiko.exe");
        if (!File.Exists(executable)) return null;
        var probed = await _probe(executable, cancellationToken);
        return probed is not null && probed.Equals(expected) ? probed : null;
    }

    private void WritePointer(string pointerName, string value)
    {
        Directory.CreateDirectory(_engineDirectory);
        var destination = Path.Combine(_engineDirectory, pointerName);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, value, new UTF8Encoding(false));
            File.Move(temporary, destination, overwrite: true);
        }
        finally { TryDeleteFile(temporary); }
    }

    private static List<string> ExtractPayload(string archivePath, string outputDirectory, string expectedRoot,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(outputDirectory);
        var files = new List<string>();
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = entry.FullName;
            if (name.Contains('\\') || name.StartsWith('/'))
                throw new EngineUpdateException("核心包包含不安全的文件路径，已拒绝。");
            var isDirectory = name.EndsWith('/');
            var parts = name.Split('/');
            var pathParts = isDirectory ? parts[..^1] : parts;
            if (pathParts.Length == 0 || pathParts.Any(p => p.Length == 0 || p == "." || p == ".."))
                throw new EngineUpdateException("核心包包含不安全的文件路径，已拒绝。");
            if (isDirectory || pathParts.Length != 2 || pathParts[0] != expectedRoot
                || !AllowedPayload.TryGetValue(pathParts[1], out var maxBytes)) continue;
            var fileName = pathParts[1];
            if (files.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                throw new EngineUpdateException("核心包包含重复的负载文件，已拒绝。");
            if (entry.Length < 0 || entry.Length > maxBytes)
                throw new EngineUpdateException($"核心包文件 {fileName} 大小异常，已拒绝。");
            var destination = Path.Combine(outputDirectory, fileName);
            using (var source = entry.Open())
            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[81920];
                long copied = 0;
                while (true)
                {
                    var read = source.Read(buffer, 0, buffer.Length);
                    if (read == 0) break;
                    copied += read;
                    if (copied > maxBytes) throw new EngineUpdateException($"核心包文件 {fileName} 超出允许的大小，已拒绝。");
                    output.Write(buffer, 0, read);
                }
                if (copied != entry.Length) throw new EngineUpdateException($"核心包文件 {fileName} 长度不一致，已拒绝。");
            }
            files.Add(fileName);
            progress?.Report(0.82 + 0.12 * files.Count / AllowedPayload.Count);
        }
        foreach (var required in RequiredPayload)
            if (!files.Contains(required, StringComparer.Ordinal))
                throw new EngineUpdateException($"核心包缺少必要文件 {required}。");
        return files;
    }

    private async Task<HttpResponseMessage> SendWithRedirectsAsync(Uri initial, CancellationToken cancellationToken)
    {
        var current = RequireOfficialUri(initial);
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (current.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null || hop == MaxRedirects)
                    throw new EngineUpdateException("下载重定向无效或次数过多。");
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (!AllowedHosts.Contains(next.Host) || next.Scheme != Uri.UriSchemeHttps)
                    throw new EngineUpdateException("下载被重定向到非官方域，已停止。");
                current = RequireOfficialUri(next);
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                response.Dispose();
                throw new EngineUpdateException(code == 404
                    ? "官方未提供所需的 Windows 核心包（404）。"
                    : code == 403 ? "官方服务暂时限制访问（403），请稍后重试。" : $"官方服务返回 HTTP {code}，请稍后重试。");
            }
            return response;
        }
        throw new EngineUpdateException("下载重定向次数过多。");
    }

    private static async Task<byte[]> ReadResponseLimitedAsync(HttpResponseMessage response, long limit, string label,
        CancellationToken cancellationToken)
    {
        var declared = response.Content.Headers.ContentLength;
        if (declared.HasValue && declared.Value > limit) throw new EngineUpdateException($"{label}超过允许的大小。");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0) break;
            if (buffer.Length + read > limit) throw new EngineUpdateException($"{label}超过允许的大小。");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static string? FindArchiveChecksum(byte[] sumsBytes, string archiveName)
    {
        var text = Encoding.UTF8.GetString(sumsBytes).TrimStart('\uFEFF');
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var match = ChecksumLine.Match(line);
            if (!match.Success) continue;
            var file = match.Groups[2].Value.TrimStart().TrimStart('*');
            if (!file.Equals(archiveName, StringComparison.Ordinal)) continue;
            var hash = match.Groups[1].Value.ToLowerInvariant();
            return IsSha256(hash) ? hash : null;
        }
        return null;
    }

    private static bool IsOfficialReleasePage(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo)
            && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.StartsWith($"/{OfficialOwner}/{OfficialRepository}/releases", StringComparison.OrdinalIgnoreCase);

    private static bool IsOfficialDownloadUri(Uri uri, string canonicalVersion, string assetName)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)
            || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return false;
        var expected = $"/{OfficialOwner}/{OfficialRepository}/releases/download/v{canonicalVersion}/{assetName}";
        return uri.AbsolutePath.Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static Uri RequireOfficialUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo) || !AllowedHosts.Contains(uri.Host))
            throw new EngineUpdateException("更新地址不是官方 HTTPS 地址，已拒绝访问。");
        return uri;
    }

    private static bool IsSha256(string value)
        => value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string LimitText(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var clean = new string(value.Where(c => !char.IsControl(c) || c is '\n' or '\r' or '\t').ToArray()).Trim();
        return clean.Length > max ? clean[..max] + "…" : clean;
    }

    public static async Task<EngineVersion?> ProbeExecutableAsync(string binaryPath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(binaryPath)) return null;
        try
        {
            var psi = new ProcessStartInfo(binaryPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-version");
            using var process = new Process { StartInfo = psi };
            if (!process.Start()) return null;
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(4), cancellationToken);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
                return null;
            }
            if (process.ExitCode != 0) return null;
            var stdout = await output.WaitAsync(TimeSpan.FromSeconds(1));
            _ = error;
            return EngineVersion.TryParseProcessOutput(stdout, out var version) ? version : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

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
