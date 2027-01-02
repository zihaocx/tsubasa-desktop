using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TsubasaDesk.Core.Updates;

namespace TsubasaDesk.Tests;

public sealed class EngineUpdateTests
{
    private const string ApiUrl = "https://api.github.com/repos/AFK-in-RL/yamabiko/releases/latest";

    [Theory]
    [InlineData("310.34", "310.34")]
    [InlineData("v0.5.0", "0.5.0")]
    [InlineData("  V310.34.1.2  ", "310.34.1.2")]
    [InlineData("1.0", "1.0")]
    [InlineData("v313.05", "313.05")]
    public void Valid_release_versions_are_canonicalized(string raw, string canonical)
    {
        Assert.True(EngineVersion.TryParse(raw, out var version));
        Assert.Equal(canonical, version!.Canonical);
        Assert.Equal(version, EngineVersion.TryParse(canonical, out var roundtrip) ? roundtrip : null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v")]
    [InlineData("310")]
    [InlineData("310.")]
    [InlineData(".34")]
    [InlineData("310.034")]
    [InlineData("310.005")]
    [InlineData("310.34.1.2.3")]
    [InlineData("310.34-beta")]
    [InlineData("310.34\\..\\x")]
    [InlineData("310.34:secret")]
    [InlineData("1234567.1")]
    [InlineData("310.-1")]
    public void Unsafe_or_malformed_release_versions_are_rejected(string? raw)
    {
        Assert.False(EngineVersion.TryParse(raw, out var version));
        Assert.Null(version);
    }

    [Fact]
    public void Versions_compare_numerically_and_parse_version_output()
    {
        var older = EngineVersion.TryParse("310.9", out var a) ? a! : throw new Xunit.Sdk.XunitException("invalid version");
        var newer = EngineVersion.TryParse("310.34", out var b) ? b! : throw new Xunit.Sdk.XunitException("invalid version");
        Assert.True(newer > older);
        Assert.True(EngineVersion.TryParse("310.9.0", out var padded));
        Assert.Equal(older, padded);
        Assert.Equal(older.GetHashCode(), padded!.GetHashCode());
        Assert.True(EngineVersion.TryParse("310.34.1", out var patch) && patch! > newer);

        Assert.True(EngineVersion.TryParseProcessOutput("yamabiko 310.34 (abcdef)\r\n", out var parsed));
        Assert.Equal("310.34", parsed!.Canonical);
        Assert.True(EngineVersion.TryParseProcessOutput("310.50\n", out parsed));
        Assert.Equal("310.50", parsed!.Canonical);
        Assert.False(EngineVersion.TryParseProcessOutput("yamabiko dev-build", out _));
        Assert.False(EngineVersion.TryParseProcessOutput("", out _));
    }

    [Fact]
    public async Task Check_accepts_only_official_windows_assets_and_reports_update_state()
    {
        using var fixture = new UpdateFixture("310.50");
        using var env = new UpdateEnvironment(fixture, "310.34");
        using var client = new HttpClient(fixture.Handler);
        using var service = new EngineUpdateService(env.AppDirectory, env.DataDirectory, client, UpdateEnvironment.FakeProbe);

        var check = await service.CheckForUpdateAsync();

        Assert.True(check.HasUpdate);
        Assert.Equal("310.34", check.CurrentVersion.Canonical);
        Assert.Equal("310.50", check.LatestVersion.Canonical);
        Assert.Equal("yamabiko-310.50-windows-amd64.zip", check.Release.Archive.Name);
        Assert.Equal("SHA256SUMS-310.50", check.Release.Checksums.Name);
        Assert.Equal(fixture.ArchiveSha256, check.Release.Archive.Sha256);
        Assert.Equal(new Uri("https://github.com/AFK-in-RL/yamabiko/releases/tag/v310.50"), check.Release.PageUri);
        Assert.Equal(new[] { new Uri(ApiUrl) }, fixture.Requests);

        var newer = new UpdateEnvironment(fixture, "310.99");
        using var newerService = new EngineUpdateService(newer.AppDirectory, newer.DataDirectory, client, UpdateEnvironment.FakeProbe);
        var current = await newerService.CheckForUpdateAsync();
        Assert.False(current.HasUpdate);
        var error = await Assert.ThrowsAsync<EngineUpdateException>(() => newerService.PrepareAsync(current));
        Assert.Contains("最新版本", error.Message);
    }

    [Fact]
    public async Task Zero_padded_313_release_uses_its_official_asset_names_and_version_directory()
    {
        using var fixture = new UpdateFixture("313.05");
        fixture.AddEntry("yamabiko-313.05-windows-amd64/yamabiko_gui.exe",
            Encoding.UTF8.GetBytes("official GUI payload is not installed"));
        fixture.AddEntry("yamabiko-313.05-windows-amd64/data/app.so",
            Encoding.UTF8.GetBytes("Flutter runtime is not installed"));
        fixture.BuildArchive();
        using var env = new UpdateEnvironment(fixture, "312.25");
        using var client = new HttpClient(fixture.Handler);
        using var service = new EngineUpdateService(env.AppDirectory, env.DataDirectory, client, UpdateEnvironment.FakeProbe);

        var check = await service.CheckForUpdateAsync();
        var package = await service.PrepareAsync(check);
        var activated = await service.ActivateAsync(package);

        Assert.Equal("313.05", check.LatestVersion.Canonical);
        Assert.Equal("yamabiko-313.05-windows-amd64.zip", check.Release.Archive.Name);
        Assert.Equal("SHA256SUMS-313.05", check.Release.Checksums.Name);
        Assert.DoesNotContain(package.Files, name => name.Contains("gui", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("313.05", activated.Version.Canonical);
        Assert.Equal("313.05", (await service.GetInstalledVersionAsync())!.Canonical);
        Assert.Equal(
            Path.Combine(env.AppDirectory, "engine", "versions", "313.05", "yamabiko.exe"),
            service.ResolveInstalledBinary());
    }

    [Fact]
    public async Task Check_rejects_untrusted_asset_hosts_and_missing_windows_package()
    {
        using var fixture = new UpdateFixture("310.50");
        using var env = new UpdateEnvironment(fixture, "310.34");
        using var client = new HttpClient(fixture.Handler);
        using var service = new EngineUpdateService(env.AppDirectory, env.DataDirectory, client, UpdateEnvironment.FakeProbe);

        fixture.ArchiveUrl = "https://evil.example/yamabiko-310.50-windows-amd64.zip";
        var badHost = await Assert.ThrowsAsync<EngineUpdateException>(() => service.CheckForUpdateAsync());
        Assert.Contains("不在受信任的域", badHost.Message);

        fixture.ArchiveUrl = fixture.ExpectedArchiveUrl;
        fixture.IncludeChecksumsAsset = false;
        var missing = await Assert.ThrowsAsync<EngineUpdateException>(() => service.CheckForUpdateAsync());
        Assert.Contains("缺少 Windows 核心包", missing.Message);
    }

    [Fact]
    public async Task Prepare_downloads_verifies_and_extracts_only_allowlisted_payload()
    {
        using var fixture = new UpdateFixture("310.50");
        fixture.AddEntry("yamabiko-gui.exe", Encoding.UTF8.GetBytes("bundled desktop UI is not copied"));
        fixture.AddEntry("resources/app.asar", Encoding.UTF8.GetBytes("nested runtime is not copied"));
        fixture.BuildArchive();
        using var env = new UpdateEnvironment(fixture, "310.34");
        using var client = new HttpClient(fixture.Handler);
        using var service = new EngineUpdateService(env.AppDirectory, env.DataDirectory, client, UpdateEnvironment.FakeProbe);
        var check = await service.CheckForUpdateAsync();
        var progress = new RecordingProgress();

        var package = await service.PrepareAsync(check, progress);

        Assert.Equal("310.50", package.Version.Canonical);
        Assert.Equal(fixture.ArchiveSha256, package.ArchiveSha256);
        Assert.Equal(fixture.Archive.Length, package.DownloadedBytes);
        Assert.StartsWith(Path.Combine(env.DataDirectory, "updates", "engine", "prepared") + Path.DirectorySeparatorChar, package.Directory);
        Assert.Contains("yamabiko.exe", package.Files);
        Assert.Contains("wintun.dll", package.Files);
        Assert.Contains("README.md", package.Files);
        Assert.DoesNotContain("yamabiko-gui.exe", package.Files);
        Assert.DoesNotContain("app.asar", package.Files);
        Assert.False(File.Exists(Path.Combine(package.Directory, "yamabiko-gui.exe")));
        Assert.False(Directory.Exists(Path.Combine(package.Directory, "resources")));
        Assert.Equal("310.50", File.ReadAllText(Path.Combine(package.Directory, "yamabiko.exe")));
        Assert.Empty(Directory.GetFiles(Path.Combine(env.DataDirectory, "updates", "engine", "downloads")));
        Assert.Empty(Directory.GetFiles(Path.Combine(env.DataDirectory, "updates", "engine", "prepared")));
        Assert.Equal(fixture.ExpectedSumsUrl, fixture.Requests[1].AbsoluteUri);
        Assert.Equal(fixture.ExpectedArchiveUrl, fixture.Requests[2].AbsoluteUri);
        Assert.Equal(1d, progress.Values[^1]);
        Assert.Equal(progress.Values.OrderBy(v => v), progress.Values);
        Assert.Equal("310.34", File.ReadAllText(Path.Combine(env.AppDirectory, "engine", "yamabiko.exe")));
        Assert.False(File.Exists(Path.Combine(env.AppDirectory, "engine", "active.txt")));
    }

    [Fact]
    public async Task Prepare_rejects_digest_or_payload_mismatch_and_cleans_temporary_files()
    {
        using var fixture = new UpdateFixture("310.50");
        using var env = new UpdateEnvironment(fixture, "310.34");
        using var client = new HttpClient(fixture.Handler);
        using var service = new EngineUpdateService(env.AppDirectory, env.DataDirectory, client, UpdateEnvironment.FakeProbe);
        var check = await service.CheckForUpdateAsync();

        fixture.ApiSha256 = new string('a', 64);
        var mismatchCheck = await service.CheckForUpdateAsync();
        var mismatch = await Assert.ThrowsAsync<EngineUpdateException>(() => service.PrepareAsync(mismatchCheck));
        Assert.Contains("发布摘要不一致", mismatch.Message);
        fixture.ApiSha256 = fixture.ArchiveSha256;

        var originalHash = fixture.ArchiveSha256;
        fixture.SumsText = $"{originalHash} *{fixture.ArchiveName}\n";
        fixture.Archive[^1] ^= 0xFF;
        var tampered = await Assert.ThrowsAsync<EngineUpdateException>(() => service.PrepareAsync(check));
        Assert.Contains("SHA-256 校验失败", tampered.Message);

        Assert.Empty(Directory.GetFiles(Path.Combine(env.DataDirectory, "updates", "engine", "downloads")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(env.DataDirectory, "updates", "engine", "prepared")));
        Assert.False(File.Exists(Path.Combine(env.AppDirectory, "engine", "active.txt")));
    }

    [Fact]
    public async Task Prepare_rejects_path_traversal_entries_and_redirects_to_untrusted_hosts()
    {
        using var fixture = new UpdateFixture("310.50");
        fixture.AddEntry("../outside.txt", Encoding.UTF8.GetBytes("must not escape"));
        fixture.BuildArchive();
        using var env = new UpdateEnvironment(fixture, "310.34");
        using var client = new HttpClient(fixture.Handler);
        using var service = new EngineUpdateService(env.AppDirectory, env.DataDirectory, client, UpdateEnvironment.FakeProbe);
        var check = await service.CheckForUpdateAsync();

        var traversal = await Assert.ThrowsAsync<EngineUpdateException>(() => service.PrepareAsync(check));
        Assert.Contains("不安全的文件路径", traversal.Message);
        Assert.Empty(Directory.GetDirectories(Path.Combine(env.DataDirectory, "updates", "engine", "prepared")));
        Assert.False(File.Exists(Path.Combine(env.AppDirectory, "outside.txt")));

        using var redirectFixture = new UpdateFixture("310.50");
        redirectFixture.RedirectSumsTo = new Uri("https://evil.example/SHA256SUMS-310.50");
        using var env2 = new UpdateEnvironment(redirectFixture, "310.34");
        using var client2 = new HttpClient(redirectFixture.Handler);
        using var service2 = new EngineUpdateService(env2.AppDirectory, env2.DataDirectory, client2, UpdateEnvironment.FakeProbe);
        var check2 = await service2.CheckForUpdateAsync();
        var redirect = await Assert.ThrowsAsync<EngineUpdateException>(() => service2.PrepareAsync(check2));
        Assert.Contains("非官方域", redirect.Message);
        Assert.DoesNotContain(redirectFixture.Requests, uri => uri.Host.Equals("evil.example", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(Directory.GetFiles(Path.Combine(env2.DataDirectory, "updates", "engine", "downloads")));
    }

    [Fact]
    public async Task Prepare_rejects_a_archive_whose_probed_version_differs_and_keeps_current_engine()
    {
        using var fixture = new UpdateFixture("310.50");
        using var env = new UpdateEnvironment(fixture, "310.34");
        using var client = new HttpClient(fixture.Handler);
        using var service = new EngineUpdateService(env.AppDirectory, env.DataDirectory, client,
            (path, ct) => Task.FromResult<EngineVersion?>(EngineVersion.TryParse(
                path.Contains(Path.DirectorySeparatorChar + "prepared" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    ? "310.51" : "310.34", out var version) ? version : null));
        var check = await service.CheckForUpdateAsync();

        var mismatch = await Assert.ThrowsAsync<EngineUpdateException>(() => service.PrepareAsync(check));
        Assert.Contains("版本号不一致", mismatch.Message);
        Assert.Empty(Directory.GetDirectories(Path.Combine(env.DataDirectory, "updates", "engine", "prepared")));
        Assert.False(File.Exists(Path.Combine(env.AppDirectory, "engine", "active.txt")));
    }

    [Fact]
    public async Task Activation_and_rollback_toggle_managed_versions_and_bundled_core_without_touching_bundled_files()
    {
        using var fixture = new UpdateFixture("310.50");
        using var env = new UpdateEnvironment(fixture, "310.34");
        using var client = new HttpClient(fixture.Handler);
        using var service = new EngineUpdateService(env.AppDirectory, env.DataDirectory, client, UpdateEnvironment.FakeProbe);
        var bundledPath = Path.Combine(env.AppDirectory, "engine", "yamabiko.exe");
        Assert.Equal(bundledPath, service.ResolveInstalledBinary());
        Assert.False(service.CanRollback());
        var noRollback = await Assert.ThrowsAsync<EngineUpdateException>(() => service.RollbackAsync());
        Assert.Contains("没有可回滚", noRollback.Message);

        var check = await service.CheckForUpdateAsync();
        var package = await service.PrepareAsync(check);
        var activated = await service.ActivateAsync(package);

        Assert.Equal("310.50", activated.Version.Canonical);
        Assert.False(activated.AlreadyActive);
        Assert.Equal("310.50", File.ReadAllText(Path.Combine(env.AppDirectory, "engine", "active.txt")));
        Assert.Equal("bundled", File.ReadAllText(Path.Combine(env.AppDirectory, "engine", "previous.txt")));
        var managedPath = Path.Combine(env.AppDirectory, "engine", "versions", "310.50", "yamabiko.exe");
        Assert.Equal(managedPath, service.ResolveInstalledBinary());
        Assert.True(File.Exists(Path.Combine(env.AppDirectory, "engine", "versions", "310.50", "wintun.dll")));
        Assert.True(File.Exists(Path.Combine(env.AppDirectory, "engine", "versions", "310.50", "WinDivert.dll")));
        Assert.True(File.Exists(Path.Combine(env.AppDirectory, "engine", "versions", "310.50", "WinDivert64.sys")));
        Assert.True(File.Exists(Path.Combine(env.AppDirectory, "engine", "versions", "310.50", "WinDivert-LICENSE.txt")));
        Assert.Equal("310.34", File.ReadAllText(bundledPath));
        Assert.True(service.CanRollback());
        Assert.False(Directory.Exists(package.Directory));
        Assert.Equal("310.50", (await service.GetInstalledVersionAsync())!.Canonical);

        var backToBundled = await service.RollbackAsync();
        Assert.Equal("310.34", backToBundled.Version.Canonical);
        Assert.Equal("310.50", backToBundled.PreviousVersion!.Canonical);
        Assert.Equal("bundled", File.ReadAllText(Path.Combine(env.AppDirectory, "engine", "active.txt")));
        Assert.Equal("310.50", File.ReadAllText(Path.Combine(env.AppDirectory, "engine", "previous.txt")));
        Assert.Equal(bundledPath, service.ResolveInstalledBinary());
        Assert.True(service.CanRollback());

        var forwardAgain = await service.RollbackAsync();
        Assert.Equal("310.50", forwardAgain.Version.Canonical);
        Assert.Equal("310.34", forwardAgain.PreviousVersion!.Canonical);
        Assert.Equal(managedPath, service.ResolveInstalledBinary());
        Assert.Equal("310.34", File.ReadAllText(bundledPath));
        Assert.True(Directory.Exists(Path.Combine(env.AppDirectory, "engine", "versions", "310.50")));
    }

    [Fact]
    public async Task Activation_rejects_external_or_invalid_packages_before_switching()
    {
        using var fixture = new UpdateFixture("310.50");
        using var env = new UpdateEnvironment(fixture, "310.34");
        using var client = new HttpClient(fixture.Handler);
        using var service = new EngineUpdateService(env.AppDirectory, env.DataDirectory, client, UpdateEnvironment.FakeProbe);
        var version = EngineVersion.TryParse("310.50", out var parsed) ? parsed! : throw new Xunit.Sdk.XunitException("invalid version");
        var outside = new EngineUpdatePackage(version, env.DataDirectory, ["yamabiko.exe", "wintun.dll"],
            new string('a', 64), 1);
        var escaped = await Assert.ThrowsAsync<EngineUpdateException>(() => service.ActivateAsync(outside));
        Assert.Contains("临时目录", escaped.Message);

        var package = await service.PrepareAsync(await service.CheckForUpdateAsync());
        File.WriteAllText(Path.Combine(package.Directory, "yamabiko.exe"), "310.99");
        var invalid = await Assert.ThrowsAsync<EngineUpdateException>(() => service.ActivateAsync(package));
        Assert.Contains("校验失败", invalid.Message);
        Assert.False(File.Exists(Path.Combine(env.AppDirectory, "engine", "active.txt")));
        Assert.False(service.CanRollback());
        Assert.Equal(Path.Combine(env.AppDirectory, "engine", "yamabiko.exe"), service.ResolveInstalledBinary());

        File.WriteAllText(Path.Combine(package.Directory, "yamabiko.exe"), "310.50");
        var retried = await service.ActivateAsync(package);
        Assert.Equal("310.50", retried.Version.Canonical);
        Assert.Equal("310.50", (await service.GetInstalledVersionAsync())!.Canonical);
    }

    [Fact]
    public async Task Real_bundled_binary_probe_reads_version_without_starting_a_tunnel()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "engine", "yamabiko.exe");
        Assert.Equal("314.75", (await EngineUpdateService.ProbeExecutableAsync(bundled))!.Canonical);
        Assert.Null(await EngineUpdateService.ProbeExecutableAsync(bundled + ".missing"));
    }

    private sealed class RecordingProgress : IProgress<double>
    {
        public List<double> Values { get; } = [];
        public void Report(double value) => Values.Add(value);
    }

    private sealed class UpdateEnvironment : IDisposable
    {
        private readonly TemporaryDirectory _dir = new("engine-update");
        public string AppDirectory { get; }
        public string DataDirectory { get; }

        public UpdateEnvironment(UpdateFixture fixture, string bundled)
        {
            AppDirectory = Path.Combine(_dir.Path, "app");
            DataDirectory = Path.Combine(_dir.Path, "data");
            Directory.CreateDirectory(Path.Combine(AppDirectory, "engine"));
            File.WriteAllText(Path.Combine(AppDirectory, "engine", "yamabiko.exe"), bundled);
            foreach (var sidecar in new[] { "WinDivert.dll", "WinDivert64.sys", "WinDivert-LICENSE.txt" })
                File.Copy(Path.Combine(AppContext.BaseDirectory, "engine", sidecar),
                    Path.Combine(AppDirectory, "engine", sidecar));
        }

        public static Task<EngineVersion?> FakeProbe(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(path)) return Task.FromResult<EngineVersion?>(null);
            var text = File.ReadAllText(path).Trim();
            return Task.FromResult(EngineVersion.TryParse(text, out var version) ? version : null);
        }

        public void Dispose() => _dir.Dispose();
    }

    private sealed class UpdateFixture : IDisposable
    {
        private readonly List<(string Name, byte[] Data)> _extra = [];
        public string Version { get; }
        public string ArchiveName => $"yamabiko-{Version}-windows-amd64.zip";
        public string ExpectedSumsUrl => $"https://github.com/AFK-in-RL/yamabiko/releases/download/v{Version}/SHA256SUMS-{Version}";
        public string ExpectedArchiveUrl => $"https://github.com/AFK-in-RL/yamabiko/releases/download/v{Version}/{ArchiveName}";
        public string? ArchiveUrl { get; set; }
        public bool IncludeChecksumsAsset { get; set; } = true;
        public byte[] Archive { get; set; }
        public string ArchiveSha256 => Convert.ToHexString(SHA256.HashData(Archive)).ToLowerInvariant();
        public string? ApiSha256 { get; set; }
        public string? SumsText { get; set; }
        public Uri? RedirectSumsTo { get; set; }
        public List<Uri> Requests { get; } = [];
        public HttpMessageHandler Handler => new StubHandler(Respond);

        public UpdateFixture(string version)
        {
            Version = version;
            Archive = [];
            BuildArchive();
        }

        public void AddEntry(string entryName, byte[] contents) => _extra.Add((entryName, contents));

        public void BuildArchive()
        {
            var entries = new List<(string Name, byte[] Data)>
            {
                ($"yamabiko-{Version}-windows-amd64/yamabiko.exe", Encoding.UTF8.GetBytes(Version)),
                ($"yamabiko-{Version}-windows-amd64/wintun.dll", Encoding.UTF8.GetBytes("test-wintun-placeholder")),
                ($"yamabiko-{Version}-windows-amd64/README.md", Encoding.UTF8.GetBytes("# readme"))
            };
            entries.AddRange(_extra);
            Archive = CreateArchive(version: Version, entries: entries.ToArray());
        }

        public static byte[] CreateArchive(string version, (string Name, byte[] Data)[] entries)
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (name, data) in entries)
                {
                    var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                    using var output = entry.Open();
                    output.Write(data);
                }
            }
            return stream.ToArray();
        }

        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            if (uri.AbsoluteUri == ApiUrl)
            {
                var archiveName = ArchiveName;
                var assets = new List<Dictionary<string, object?>>
                {
                    new()
                    {
                        ["name"] = archiveName,
                        ["browser_download_url"] = ArchiveUrl ?? ExpectedArchiveUrl,
                        ["size"] = Archive.Length,
                        ["digest"] = "sha256:" + (ApiSha256 ?? ArchiveSha256)
                    }
                };
                if (IncludeChecksumsAsset)
                {
                    assets.Add(new()
                    {
                        ["name"] = $"SHA256SUMS-{Version}",
                        ["browser_download_url"] = ExpectedSumsUrl,
                        ["size"] = Encoding.UTF8.GetByteCount(SumsText ?? $"{ArchiveSha256} *{archiveName}\n"),
                        ["digest"] = null
                    });
                }
                var json = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["tag_name"] = "v" + Version,
                    ["draft"] = false,
                    ["prerelease"] = false,
                    ["published_at"] = "2026-12-20T10:00:00Z",
                    ["html_url"] = $"https://github.com/AFK-in-RL/yamabiko/releases/tag/v{Version}",
                    ["body"] = "Fixture release notes",
                    ["assets"] = assets
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (uri.AbsoluteUri == ExpectedSumsUrl)
            {
                if (RedirectSumsTo is not null)
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                    redirect.Headers.Location = RedirectSumsTo;
                    return redirect;
                }
                var bytes = Encoding.UTF8.GetBytes(SumsText ?? $"{ArchiveSha256} *{ArchiveName}\n");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            }
            if (uri.AbsoluteUri == (ArchiveUrl ?? ExpectedArchiveUrl))
            {
                // Omitting Content-Length exercises the streaming limit and final byte-count checks.
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(Archive)) };
                return response;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        public void Dispose() { }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_responder(request));
        }
    }
}
