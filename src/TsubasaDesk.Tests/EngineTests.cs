using System.Diagnostics;
using System.Text.RegularExpressions;
using TsubasaDesk.Core.Engine;

namespace TsubasaDesk.Tests;

public sealed class EngineTests
{
    private static string BundledEngine => Path.Combine(AppContext.BaseDirectory, "engine", "yamabiko.exe");

    [Fact]
    public async Task Bundled_engine_starts_in_local_proxy_mode_reports_status_and_supports_restart()
    {
        Assert.True(File.Exists(BundledEngine), "The test build must copy the bundled engine beside the test assembly.");
        using var dir = new TemporaryDirectory("engine");
        var runtime = Path.Combine(dir.Path, "runtime");
        await using var engine = new YamabikoEngine(BundledEngine, runtime);
        var profile = TestProfiles.Valid(secret: "ephemeral-test-password-with-no-real-access");
        profile.Servers = ["127.0.0.1:9"]; // discard port; no real node is contacted
        profile.Calibrate = false;

        Assert.Equal(EnginePhase.Idle, engine.Snapshot().Phase);
        Assert.False(engine.IsActive);
        await engine.StopAsync(); // idempotent while idle
        Assert.Equal(EnginePhase.Idle, engine.Snapshot().Phase);

        try
        {
            await engine.StartAsync(profile);

            Assert.True(engine.IsActive);
            var running = await WaitForAsync(engine, s => s.Phase is EnginePhase.Running or EnginePhase.Faulted);
            Assert.True(running.Phase == EnginePhase.Running, $"Expected running engine, got {running.Phase}: {running.Error}");
            Assert.Equal("310.34", running.ControlVersion);
            Assert.Matches(new Regex(@"^127\.0\.0\.1:\d+$"), running.ProxyAddress);
            Assert.False(running.Secured, "A discarded endpoint must never be reported as a protected tunnel.");
            Assert.NotNull(running.StartedAt);

            var configPath = Path.Combine(runtime, "yamabiko.toml");
            Assert.True(File.Exists(configPath));
            var generated = await File.ReadAllTextAsync(configPath);
            Assert.DoesNotContain(profile.Password, generated, StringComparison.Ordinal);
            Assert.Contains($"socks-listen = \"{running.ProxyAddress}\"", generated);
            Assert.Matches(new Regex(@"control = ""127\.0\.0\.1:\d+"""), generated);
            Assert.Contains("domestic = \"none\"", generated);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.StartAsync(profile));
            Assert.Contains("已有连接", ex.Message);

            await engine.StopAsync();

            var stopped = engine.Snapshot();
            Assert.Equal(EnginePhase.Idle, stopped.Phase);
            Assert.False(engine.IsActive);
            Assert.False(stopped.Secured);
            Assert.Equal("", stopped.ProxyAddress);
            Assert.False(File.Exists(configPath));
            Assert.Empty(Directory.GetFiles(runtime));

            // The same supervisor can be started again after its child and secrets are cleaned up.
            await engine.StartAsync(profile);
            var restarted = await WaitForAsync(engine, s => s.Phase is EnginePhase.Running or EnginePhase.Faulted);
            Assert.True(restarted.Phase == EnginePhase.Running, restarted.Error);
            await engine.StopAsync();
            Assert.Equal(EnginePhase.Idle, engine.Snapshot().Phase);
            Assert.False(File.Exists(configPath));
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task Missing_engine_binary_is_rejected_before_any_run_state_is_entered()
    {
        using var dir = new TemporaryDirectory("engine-missing");
        await using var engine = new YamabikoEngine(Path.Combine(dir.Path, "does-not-exist.exe"), Path.Combine(dir.Path, "runtime"));

        var error = await Assert.ThrowsAsync<FileNotFoundException>(() => engine.StartAsync(TestProfiles.Valid()));

        Assert.Contains("yamabiko.exe", error.Message);
        Assert.Equal(EnginePhase.Idle, engine.Snapshot().Phase);
        Assert.False(engine.IsActive);
    }

    [Fact]
    public async Task Invalid_profile_is_rejected_and_disposed_supervisor_refuses_further_starts()
    {
        using var dir = new TemporaryDirectory("engine-invalid");
        var engine = new YamabikoEngine(BundledEngine, Path.Combine(dir.Path, "runtime"));
        var invalid = TestProfiles.Valid();
        invalid.Transport = "tcp";

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.StartAsync(invalid));
        Assert.Contains("UDP", error.Message);
        Assert.Equal(EnginePhase.Idle, engine.Snapshot().Phase);
        var early = engine.Snapshot();
        Assert.Equal("", early.Error);
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "runtime")));

        await engine.DisposeAsync();
        await engine.DisposeAsync(); // idempotent
        await Assert.ThrowsAsync<ObjectDisposedException>(() => engine.StartAsync(TestProfiles.Valid()));
    }

    [Fact]
    public async Task Bundled_engine_reports_a_real_version_without_starting_a_tunnel()
    {
        var info = new ProcessStartInfo(BundledEngine)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add("-version");
        using var process = Process.Start(info);
        Assert.NotNull(process);
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, process.ExitCode);
        Assert.Contains("310.34", stdout + stderr);
    }

    private static async Task<EngineSnapshot> WaitForAsync(YamabikoEngine engine, Func<EngineSnapshot, bool> predicate)
    {
        var timeout = Stopwatch.StartNew();
        EngineSnapshot snapshot;
        do
        {
            snapshot = engine.Snapshot();
            if (predicate(snapshot)) return snapshot;
            await Task.Delay(100);
        } while (timeout.Elapsed < TimeSpan.FromSeconds(8));
        return engine.Snapshot();
    }
}
