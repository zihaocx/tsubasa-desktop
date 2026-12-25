using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TsubasaDesk.Core.Updates;

namespace TsubasaDesk.Tests;

public sealed class AppUpdateTests
{
    [Fact]
    public void Version_parsing_normalizes_and_rejects_invalid_values()
    {
        Assert.True(AppUpdateService.TryParseVersion("v0.8.0", out var version));
        Assert.Equal(new Version(0, 8, 0), version);
        Assert.True(AppUpdateService.TryParseVersion("1.2.3-beta+build", out var pre));
        Assert.Equal(new Version(1, 2, 3), pre);
        Assert.True(AppUpdateService.TryParseVersion("2.1", out var two));
        Assert.Equal(new Version(2, 1, 0), two);
        Assert.False(AppUpdateService.TryParseVersion("", out _));
        Assert.False(AppUpdateService.TryParseVersion("latest", out _));
        Assert.Equal(new Version(0, 8, 0), AppUpdateService.NormalizeVersion(new Version(0, 8, 0, 1234)));
    }

    [Fact]
    public void Latest_release_parser_requires_an_official_newer_stable_windows_archive()
    {
        var json = ReleaseJson("v0.9.0");
        var check = AppUpdateService.ParseLatestRelease(json, new Version(0, 8, 0));

        Assert.True(check.HasUpdate);
        Assert.Equal(new Version(0, 9, 0), check.LatestVersion);
        Assert.Equal("0.9.0", check.Update!.Version);
        Assert.Equal("v0.9.0", check.Update.Tag);
        Assert.Equal("https://github.com/zihaocx/tsubasa-desktop/releases/download/v0.9.0/TsubasaDesk-win-x64.zip", check.Update.ArchiveUri.ToString());
        Assert.Equal("https://github.com/zihaocx/tsubasa-desktop/releases/download/v0.9.0/TsubasaDesk-win-x64.zip.sha256", check.Update.ChecksumUri.ToString());
        Assert.Equal(new string('a', 64), check.Update.ArchiveSha256);
        Assert.Equal(123456, check.Update.ArchiveSizeBytes);
        Assert.Contains("Release notes", check.Update.Notes);

        Assert.False(AppUpdateService.ParseLatestRelease(ReleaseJson("v0.8.0"), new Version(0, 8, 0)).HasUpdate);
        Assert.False(AppUpdateService.ParseLatestRelease(ReleaseJson("v0.7.9"), new Version(0, 8, 0)).HasUpdate);
        Assert.Throws<AppUpdateException>(() => AppUpdateService.ParseLatestRelease(ReleaseJson("v0.9.0", prerelease: true), new Version(0, 8, 0)));
        Assert.Throws<AppUpdateException>(() => AppUpdateService.ParseLatestRelease(ReleaseJson("v0.9.0", draft: true), new Version(0, 8, 0)));
        Assert.Throws<AppUpdateException>(() => AppUpdateService.ParseLatestRelease(ReleaseJson("v0.9.0", zipHost: "evil.example"), new Version(0, 8, 0)));
        Assert.Throws<AppUpdateException>(() => AppUpdateService.ParseLatestRelease(ReleaseJson("v0.9.0", includeChecksum: false), new Version(0, 8, 0)));
        Assert.Throws<AppUpdateException>(() => AppUpdateService.ParseLatestRelease("not json", new Version(0, 8, 0)));
    }

    [Fact]
    public async Task Check_for_update_uses_http_client_and_handles_http_errors()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Equal(AppUpdateService.ApiUrl, request.RequestUri!.ToString());
            var json = ReleaseJson("v0.9.0");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        });
        using var service = new AppUpdateService(AppContext.BaseDirectory, Path.Combine(Path.GetTempPath(), "tsubasa-test-unused"), new Version(0, 8, 0), new HttpClient(handler));
        var check = await service.CheckForUpdateAsync();
        Assert.True(check.HasUpdate);

        var error = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        using var failing = new AppUpdateService(AppContext.BaseDirectory, Path.Combine(Path.GetTempPath(), "tsubasa-test-unused"), new Version(0, 8, 0), new HttpClient(error));
        var ex = await Assert.ThrowsAsync<AppUpdateException>(() => failing.CheckForUpdateAsync());
        Assert.Contains("403", ex.Message);
    }

    [Fact]
    public async Task Prepare_downloads_checksum_and_zip_extracts_validates_and_rejects_digest_mismatch()
    {
        using var dir = new TemporaryDirectory("app-update-prepare");
        var hostExe = Path.Combine(AppContext.BaseDirectory, "testhost.exe");
        Assert.True(File.Exists(hostExe));
        var fakeVersion = FileVersionInfo.GetVersionInfo(hostExe).ProductVersion ?? "";
        Assert.True(AppUpdateService.TryParseVersion(fakeVersion, out var releaseVersion));
        var versionText = releaseVersion.ToString(3);
        var tag = "v" + versionText;
        var zipBytes = BuildUpdateZip(hostExe);
        var hash = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        var checksumBytes = Encoding.UTF8.GetBytes($"{hash}  TsubasaDesk-win-x64.zip\n");
        var release = new AppReleaseInfo(versionText, tag,
            new Uri($"https://github.com/zihaocx/tsubasa-desktop/releases/tag/{tag}"),
            new Uri($"https://github.com/zihaocx/tsubasa-desktop/releases/download/{tag}/TsubasaDesk-win-x64.zip"),
            new Uri($"https://github.com/zihaocx/tsubasa-desktop/releases/download/{tag}/TsubasaDesk-win-x64.zip.sha256"),
            zipBytes.Length, hash, "notes", DateTimeOffset.UtcNow);
        var handler = new StubHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(request.RequestUri!.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal) ? checksumBytes : zipBytes)
        });
        using var service = new AppUpdateService(dir.Path, Path.Combine(dir.Path, "data"), new Version(0, 8, 0), new HttpClient(handler));
        var check = new AppUpdateCheck(new Version(0, 8, 0), releaseVersion, release);

        var package = await service.PrepareAsync(check);

        Assert.Equal(releaseVersion, package.Version);
        Assert.Equal(hash, package.Sha256);
        Assert.StartsWith(Path.Combine(dir.Path, "data", "updates", "app", "staging"), package.StagingDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(package.StagingDirectory, "TsubasaDesk.exe")));
        Assert.True(File.Exists(Path.Combine(package.StagingDirectory, "engine", "yamabiko.exe")));
        Assert.Empty(Directory.GetFiles(Path.Combine(dir.Path, "data", "updates", "app", "downloads")));

        var badRelease = release with { ArchiveSha256 = new string('0', 64) };
        var badCheck = new AppUpdateCheck(new Version(0, 8, 0), releaseVersion, badRelease);
        using var secondDir = new TemporaryDirectory("app-update-bad-digest");
        using var badService = new AppUpdateService(secondDir.Path, Path.Combine(secondDir.Path, "data"), new Version(0, 8, 0), new HttpClient(new StubHandler(request =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(request.RequestUri!.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal) ? checksumBytes : zipBytes)
            })));
        var ex = await Assert.ThrowsAsync<AppUpdateException>(() => badService.PrepareAsync(badCheck));
        Assert.Contains("摘要不一致", ex.Message);

        var wrongChecksum = Encoding.UTF8.GetBytes($"{new string('0', 64)}  TsubasaDesk-win-x64.zip\n");
        using var thirdDir = new TemporaryDirectory("app-update-bad-hash");
        using var thirdService = new AppUpdateService(thirdDir.Path, Path.Combine(thirdDir.Path, "data"), new Version(0, 8, 0),
            new HttpClient(new StubHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(request.RequestUri!.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal) ? wrongChecksum : zipBytes)
            })));
        var badHashCheck = new AppUpdateCheck(new Version(0, 8, 0), releaseVersion, release with { ArchiveSha256 = null });
        var hashEx = await Assert.ThrowsAsync<AppUpdateException>(() => thirdService.PrepareAsync(badHashCheck));
        Assert.Contains("SHA-256 校验失败", hashEx.Message);
        Assert.False(Directory.Exists(Path.Combine(thirdDir.Path, "data", "updates", "app", "staging", versionText)));
    }

    [Fact]
    public void Directory_installer_overwrites_with_backup_preserves_user_data_and_rolls_back_on_failure()
    {
        using var dir = new TemporaryDirectory("app-install");
        var source = Path.Combine(dir.Path, "source");
        var target = Path.Combine(dir.Path, "target");
        var backup = Path.Combine(dir.Path, "backup");
        WriteFile(source, "TsubasaDesk.exe", "NEW-EXE");
        WriteFile(source, "engine\\new.dll", "NEW-DLL");
        WriteFile(source, "new-only.txt", "NEW");
        WriteFile(target, "TsubasaDesk.exe", "OLD-EXE");
        WriteFile(target, "old-only.dll", "OLD-DLL");
        WriteFile(target, "engine\\old.dll", "OLD-ENGINE");
        WriteFile(target, "engine\\versions\\310.34\\yamabiko.exe", "CORE-VERSION");
        WriteFile(target, "UserData\\profiles.dat", "USER-DATA");

        var returned = AppDirectoryInstaller.ApplyDirectory(source, target, backup);

        Assert.Equal(backup, returned);
        Assert.Equal("NEW-EXE", File.ReadAllText(Path.Combine(target, "TsubasaDesk.exe")));
        Assert.Equal("NEW-DLL", File.ReadAllText(Path.Combine(target, "engine", "new.dll")));
        Assert.Equal("NEW", File.ReadAllText(Path.Combine(target, "new-only.txt")));
        Assert.Equal("OLD-DLL", File.ReadAllText(Path.Combine(target, "old-only.dll")));
        Assert.Equal("OLD-ENGINE", File.ReadAllText(Path.Combine(target, "engine", "old.dll")));
        Assert.Equal("CORE-VERSION", File.ReadAllText(Path.Combine(target, "engine", "versions", "310.34", "yamabiko.exe")));
        Assert.Equal("USER-DATA", File.ReadAllText(Path.Combine(target, "UserData", "profiles.dat")));
        Assert.Equal("OLD-EXE", File.ReadAllText(Path.Combine(backup, "TsubasaDesk.exe")));
        Assert.Equal("OLD-DLL", File.ReadAllText(Path.Combine(backup, "old-only.dll")));
        Assert.False(File.Exists(Path.Combine(backup, "UserData", "profiles.dat")));

        var failSource = Path.Combine(dir.Path, "fail-source");
        var failTarget = Path.Combine(dir.Path, "fail-target");
        var failBackup = Path.Combine(dir.Path, "fail-backup");
        WriteFile(failSource, "TsubasaDesk.exe", "BROKEN-NEW");
        WriteFile(failSource, "blocked.txt", "NEW-FILE");
        WriteFile(failTarget, "TsubasaDesk.exe", "GOOD-OLD");
        WriteFile(failTarget, "old-only.dll", "KEEP-OLD");
        Directory.CreateDirectory(Path.Combine(failTarget, "blocked.txt"));

        Assert.Throws<IOException>(() => AppDirectoryInstaller.ApplyDirectory(failSource, failTarget, failBackup));
        Assert.Equal("GOOD-OLD", File.ReadAllText(Path.Combine(failTarget, "TsubasaDesk.exe")));
        Assert.Equal("KEEP-OLD", File.ReadAllText(Path.Combine(failTarget, "old-only.dll")));
        Assert.False(File.Exists(Path.Combine(failTarget, "blocked.txt")));
    }

    [Fact]
    public void Updater_arguments_parse_and_transient_cleanup_keeps_backups()
    {
        var args = new[]
        {
            "--apply-update", "--source", "C:\\tmp\\source", "--target", "C:\\tmp\\target",
            "--data-dir", "C:\\tmp\\data", "--wait-pid", "1234", "--relaunch", "C:\\tmp\\target\\TsubasaDesk.exe",
            "--mode", "update", "--helper-dir", "C:\\tmp\\data\\updates\\app\\helper"
        };
        Assert.True(AppUpdateService.TryParseUpdaterArguments(args, out var request));
        Assert.Equal(Path.GetFullPath("C:\\tmp\\source"), request.SourceDirectory);
        Assert.Equal(1234, request.WaitProcessId);
        Assert.Equal("update", request.Mode);
        Assert.NotNull(request.HelperDirectory);
        Assert.False(AppUpdateService.TryParseUpdaterArguments(["--apply-update", "--source"], out _));
        Assert.False(AppUpdateService.TryParseUpdaterArguments(["something-else"], out _));

        using var dir = new TemporaryDirectory("app-update-cleanup");
        var root = Path.Combine(dir.Path, "updates", "app");
        WriteFile(root, "staging\\1.0\\file.txt", "stage");
        WriteFile(root, "downloads\\package.zip", "download");
        WriteFile(root, "helper\\helper.exe", "helper");
        WriteFile(root, "backups\\old\\TsubasaDesk.exe", "backup");
        WriteFile(root, "logs\\old.log", "log");
        AppUpdateService.CleanupTransientFiles(dir.Path);
        Assert.False(Directory.Exists(Path.Combine(root, "staging")));
        Assert.False(Directory.Exists(Path.Combine(root, "downloads")));
        Assert.False(Directory.Exists(Path.Combine(root, "helper")));
        Assert.True(File.Exists(Path.Combine(root, "backups", "old", "TsubasaDesk.exe")));
        Assert.True(File.Exists(Path.Combine(root, "logs", "old.log")));
    }

    private static string ReleaseJson(string tag, bool prerelease = false, bool draft = false, string zipHost = "github.com", bool includeChecksum = true)
    {
        var assets = new List<object>
        {
            new
            {
                name = AppUpdateService.ArchiveAssetName,
                size = 123456,
                browser_download_url = $"https://{zipHost}/zihaocx/tsubasa-desktop/releases/download/{tag}/{AppUpdateService.ArchiveAssetName}",
                digest = "sha256:" + new string('a', 64)
            }
        };
        if (includeChecksum)
        {
            assets.Add(new
            {
                name = AppUpdateService.ChecksumAssetName,
                size = 90,
                browser_download_url = $"https://github.com/zihaocx/tsubasa-desktop/releases/download/{tag}/{AppUpdateService.ChecksumAssetName}",
                digest = "sha256:" + new string('b', 64)
            });
        }
        return JsonSerializer.Serialize(new
        {
            tag_name = tag,
            draft,
            prerelease,
            html_url = $"https://github.com/zihaocx/tsubasa-desktop/releases/tag/{tag}",
            body = "Release notes for the desktop app.",
            published_at = "2026-12-25T12:00:00Z",
            assets
        });
    }

    private static byte[] BuildUpdateZip(string executablePath)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var exeEntry = archive.CreateEntry("TsubasaDesk.exe");
            using (var target = exeEntry.Open())
            using (var source = File.OpenRead(executablePath))
                source.CopyTo(target);
            var engineEntry = archive.CreateEntry("engine/yamabiko.exe");
            using (var target = engineEntry.Open())
                target.Write(new byte[] { 1, 2, 3, 4 });
        }
        return output.ToArray();
    }

    private static void WriteFile(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
