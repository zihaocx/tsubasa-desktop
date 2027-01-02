using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using TsubasaDesk.Core.Engine;
using TsubasaDesk.Core.Networking;
using TsubasaDesk.Core.Routing;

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
        // This test covers the compatibility path where the user explicitly
        // turns smart routing off: the core's SOCKS listener is exposed directly.
        profile.BypassMainland = false;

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
            Assert.Equal("314.75", running.ControlVersion);
            Assert.Matches(new Regex(@"^127\.0\.0\.1:\d+$"), running.ProxyAddress);
            Assert.False(running.Secured, "A discarded endpoint must never be reported as a protected tunnel.");
            Assert.False(running.SmartRouting);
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
            Assert.False(stopped.SmartRouting);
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
    public async Task Bundled_engine_default_smart_routing_keeps_core_private_and_exposes_mixed_front()
    {
        using var dir = new TemporaryDirectory("engine-smart");
        var runtime = Path.Combine(dir.Path, "runtime");
        var destination = new TcpListener(IPAddress.Loopback, 0);
        destination.Start();
        var destinationPort = ((IPEndPoint)destination.LocalEndpoint).Port;
        var echoTask = Task.Run(async () =>
        {
            using var accepted = await destination.AcceptTcpClientAsync();
            var stream = accepted.GetStream();
            var buffer = new byte[128];
            var read = await stream.ReadAsync(buffer);
            await stream.WriteAsync(buffer.AsMemory(0, read));
        });
        await using var engine = new YamabikoEngine(BundledEngine, runtime);
        var profile = TestProfiles.Valid(secret: "ephemeral-test-password-with-no-real-access");
        profile.Servers = ["127.0.0.1:9"]; // core cannot establish a real tunnel; direct routing is independent of it
        profile.Calibrate = false;
        Assert.True(profile.BypassMainland);
        var configPath = Path.Combine(runtime, "yamabiko.toml");
        try
        {
            await engine.StartAsync(profile);
            var running = await WaitForAsync(engine, s => s.Phase is EnginePhase.Running or EnginePhase.Faulted);
            Assert.True(running.Phase == EnginePhase.Running, running.Error);
            Assert.True(running.SmartRouting);
            Assert.Matches(new Regex(@"^127\.0\.0\.1:(108[0-9]|1090)$"), running.ProxyAddress);
            Assert.False(running.Secured);

            var generated = await File.ReadAllTextAsync(configPath);
            Assert.DoesNotContain(profile.Password, generated, StringComparison.Ordinal);
            var backend = Regex.Match(generated, @"socks-listen = ""(127\.0\.0\.1:(\d+))""");
            Assert.True(backend.Success);
            Assert.NotEqual(running.ProxyAddress, backend.Groups[1].Value);
            Assert.Matches(new Regex(@"control = ""127\.0\.0\.1:\d+"""), generated);
            // The core retains its own local rule settings; selection is done by our front end.
            Assert.Contains("domestic = \"none\"", generated);

            // The advertised endpoint really is a mixed proxy. A loopback target is
            // classified Direct and echoes without ever going through the core.
            using var front = new TcpClient { NoDelay = true };
            await front.ConnectAsync(IPAddress.Loopback, int.Parse(running.ProxyAddress.Split(':')[1]));
            var frontStream = front.GetStream();
            await frontStream.WriteAsync(new byte[] { 5, 1, 0 });
            var greeting = new byte[2];
            await frontStream.ReadExactlyAsync(greeting);
            Assert.Equal(new byte[] { 5, 0 }, greeting);
            await frontStream.WriteAsync(new byte[] { 5, 1, 0, 1, 127, 0, 0, 1, (byte)(destinationPort >> 8), (byte)(destinationPort & 0xff) });
            var reply = new byte[10];
            await frontStream.ReadExactlyAsync(reply);
            Assert.Equal(0, reply[1]);
            var payload = "smart-front-direct-echo"u8.ToArray();
            await frontStream.WriteAsync(payload);
            var echoed = new byte[payload.Length];
            await frontStream.ReadExactlyAsync(echoed);
            Assert.Equal(payload, echoed);
            await echoTask.WaitAsync(TimeSpan.FromSeconds(3));

            await engine.StopAsync();
            var stopped = engine.Snapshot();
            Assert.Equal(EnginePhase.Idle, stopped.Phase);
            Assert.False(stopped.SmartRouting);
            Assert.Equal("", stopped.ProxyAddress);
            Assert.False(File.Exists(configPath));
            Assert.Empty(Directory.GetFiles(runtime));
        }
        finally
        {
            destination.Stop();
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task Bundled_engine_accepts_a_generated_official_quic_look_configuration()
    {
        using var dir = new TemporaryDirectory("engine-official-quic");
        var runtime = Path.Combine(dir.Path, "runtime");
        await using var engine = new YamabikoEngine(BundledEngine, runtime);
        var profile = LinkCodec.Decode(
            "tsubasa://ephemeral-test-password@203.0.113.10:443?ip=10.9.0.42%2F24&look=quic&sni=www.example.org#Official%20QUIC");
        // Keep the official mode fields, but never contact a real node in tests.
        profile.Servers = ["127.0.0.1:9"];
        profile.Calibrate = false;
        profile.BypassMainland = false;
        var configPath = Path.Combine(runtime, "yamabiko.toml");
        try
        {
            await engine.StartAsync(profile);
            var running = await WaitForAsync(engine, s => s.Phase is EnginePhase.Running or EnginePhase.Faulted);
            Assert.True(running.Phase == EnginePhase.Running, $"{running.Phase}: {running.Error}");
            Assert.Equal("314.75", running.ControlVersion);
            Assert.False(running.Secured);
            var generated = await File.ReadAllTextAsync(configPath);
            // The engine rewrites defaults and tunnel ports in place. Acceptance by
            // the real binary is the contract here; exact serialization is covered
            // by YamabikoConfigBuilderTests. The secret must still never hit disk.
            Assert.DoesNotContain(profile.Password, generated);
        }
        finally
        {
            await engine.StopAsync();
        }
    }

    [Fact]
    public async Task Bundled_engine_accepts_a_one_click_json_link_with_look_name()
    {
        using var dir = new TemporaryDirectory("engine-one-click-quic");
        var runtime = Path.Combine(dir.Path, "runtime");
        await using var engine = new YamabikoEngine(BundledEngine, runtime);
        var json = """
            {"v":1,"name":"One-click QUIC","password":"ephemeral-test-only","servers":["127.0.0.1:9"],"transport":"udp","obfs":false,"obfsPrefix":"none","look":"quic","lookName":"www.example.org","serverCore":"313.05","serverPorts":8,"calibrate":false}
            """;
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var profile = LinkCodec.Decode(LinkCodec.ImportPrefix + payload);
        profile.BypassMainland = false;
        var configPath = Path.Combine(runtime, "yamabiko.toml");
        try
        {
            await engine.StartAsync(profile);
            var running = await WaitForAsync(engine, s => s.Phase is EnginePhase.Running or EnginePhase.Faulted);
            Assert.True(running.Phase == EnginePhase.Running, $"{running.Phase}: {running.Error}");
            Assert.Equal("314.75", running.ControlVersion);
            var generated = await File.ReadAllTextAsync(configPath);
            Assert.Matches("transport\\s*=\\s*\"udp\"", generated);
            Assert.Matches("look\\s*=\\s*\"quic\"", generated);
            Assert.Matches("look-name\\s*=\\s*\"www\\.example\\.org\"", generated);
            Assert.DoesNotContain("tcp-sni", generated);
        }
        finally
        {
            await engine.StopAsync();
        }
    }

    [Fact]
    public async Task Bundled_engine_accepts_a_legacy_tcp_tls_link_after_migration()
    {
        using var dir = new TemporaryDirectory("engine-legacy-tcp-tls");
        var runtime = Path.Combine(dir.Path, "runtime");
        await using var engine = new YamabikoEngine(BundledEngine, runtime);
        var profile = LinkCodec.Decode(
            "tsubasa://ephemeral-test-only@203.0.113.10:443?transport=tcp&look=tls&sni=www.example.org&ip=10.9.0.42%2F24#Legacy%20TCP");
        Assert.Equal("udp", profile.Transport);
        Assert.Equal("quic", profile.Look);
        // Keep the migrated transport/look fields, but never contact a real node.
        profile.Servers = ["127.0.0.1:9"];
        profile.Calibrate = false;
        profile.BypassMainland = false;
        var configPath = Path.Combine(runtime, "yamabiko.toml");
        try
        {
            await engine.StartAsync(profile);
            var running = await WaitForAsync(engine, s => s.Phase is EnginePhase.Running or EnginePhase.Faulted);
            Assert.True(running.Phase == EnginePhase.Running, $"{running.Phase}: {running.Error}");
            Assert.Equal("314.75", running.ControlVersion);
            var generated = await File.ReadAllTextAsync(configPath);
            Assert.Matches("transport\\s*=\\s*\"udp\"", generated);
            Assert.Matches("look\\s*=\\s*\"quic\"", generated);
            Assert.Matches("look-name\\s*=\\s*\"www\\.example\\.org\"", generated);
            Assert.DoesNotMatch("transport\\s*=\\s*\"tcp\"", generated);
            Assert.DoesNotContain("tcp-sni", generated);
        }
        finally
        {
            await engine.StopAsync();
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
        invalid.FecMin = invalid.FecGen + 1;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.StartAsync(invalid));
        Assert.Contains("FEC", error.Message);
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
        Assert.Contains("314.75", stdout + stderr);
    }

    [Fact]
    public async Task Bundled_engine_check_accepts_generated_tun_config_without_creating_an_adapter()
    {
        using var dir = new TemporaryDirectory("engine-tun-check");
        var profile = TestProfiles.Valid();
        profile.Servers = ["127.0.0.1:9"];
        profile.RoutingMode = ProfileRoutingMode.Rule;
        profile.BypassMainland = true;
        profile.Dns = ["1.1.1.1", "8.8.8.8"];
        var rules = RoutingRuleSet.Parse("""
            direct domain:example.com
            proxy exact:api.example.com
            direct 203.0.113.0/24
            """).Rules;
        var configPath = Path.Combine(dir.Path, "tun.toml");
        await File.WriteAllTextAsync(configPath,
            YamabikoConfigBuilder.Build(profile, 0, 50000, null, EngineConnectionMode.Tun, rules));
        var info = new ProcessStartInfo(BundledEngine)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add("-check");
        info.ArgumentList.Add("-config");
        info.ArgumentList.Add(configPath);
        info.Environment["TSUBASA_PASSWORD"] = profile.Password;
        using var process = Process.Start(info)!;
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(process.ExitCode == 0, $"yamabiko -check failed: {stdout} {stderr}");
    }

    [Theory]
    [InlineData("faketcp", "tls")]
    [InlineData("faketcp-auto", "quic")]
    [InlineData("faketcp", "")]
    public async Task Bundled_engine_check_accepts_fake_tcp_config_with_windivert_beside_it(string transport, string look)
    {
        using var dir = new TemporaryDirectory("engine-faketcp-check");
        var profile = TestProfiles.Valid();
        profile.Servers = ["127.0.0.1:9"];
        profile.Transport = transport;
        profile.Look = look;
        profile.Sni = look.Length == 0 ? "" : "www.example.org";
        profile.Obfs = look.Length == 0 && profile.Obfs;
        profile.RoutingMode = ProfileRoutingMode.Global;
        profile.BypassMainland = false;
        var configPath = Path.Combine(dir.Path, "fake.toml");
        await File.WriteAllTextAsync(configPath,
            YamabikoConfigBuilder.Build(profile, 1080, 50000));
        var info = new ProcessStartInfo(BundledEngine)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add("-check");
        info.ArgumentList.Add("-config");
        info.ArgumentList.Add(configPath);
        info.Environment["TSUBASA_PASSWORD"] = profile.Password;
        using var process = Process.Start(info)!;
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(process.ExitCode == 0, $"yamabiko -check failed for {transport}/{look}: {stdout} {stderr}");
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
