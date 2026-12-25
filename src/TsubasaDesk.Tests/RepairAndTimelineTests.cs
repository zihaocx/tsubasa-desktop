using System.Net;
using System.Net.Sockets;
using TsubasaDesk.Core.Diagnostics;
using TsubasaDesk.Core.Networking;

namespace TsubasaDesk.Tests;

public sealed partial class ProxyAndLogTests
{
    [Fact]
    public void Repair_disables_only_a_dead_loopback_proxy_on_the_local_port_range()
    {
        using var dir = new TemporaryDirectory("proxy-repair");
        var port = FindFreeLocalProxyPort();
        var state = new SystemProxyRegistryState(
            new ProxyRegistryValue(true, "Dword", "1"),
            new ProxyRegistryValue(true, "String", $"127.0.0.1:{port}"),
            new ProxyRegistryValue(true, "String", "<local>"),
            ProxyRegistryValue.Missing);
        var backend = new FakeBackend(state);
        var manager = new SystemProxyManager(Path.Combine(dir.Path, "backup.json"), backend);

        Assert.True(manager.TryRepairStaleLocalProxy(out var repaired));
        Assert.Contains("已关闭系统代理开关", repaired);
        Assert.Equal("0", backend.State.ProxyEnable.Value);
        Assert.Equal($"127.0.0.1:{port}", backend.State.ProxyServer.Value);
        Assert.Equal("<local>", backend.State.ProxyOverride.Value);
        Assert.True(backend.RestoreCount >= 1);

        var remoteBackend = new FakeBackend(state with
        {
            ProxyEnable = new ProxyRegistryValue(true, "Dword", "1"),
            ProxyServer = new ProxyRegistryValue(true, "String", "proxy.example.test:8080")
        });
        var remoteManager = new SystemProxyManager(Path.Combine(dir.Path, "backup-remote.json"), remoteBackend);
        Assert.False(remoteManager.TryRepairStaleLocalProxy(out var untouched));
        Assert.Contains("未发现", untouched);
        Assert.Equal("1", remoteBackend.State.ProxyEnable.Value);

        var livePort = FindFreeLocalProxyPort();
        var listener = new TcpListener(IPAddress.Loopback, livePort);
        listener.Start();
        try
        {
            var liveBackend = new FakeBackend(state with
            {
                ProxyServer = new ProxyRegistryValue(true, "String", $"127.0.0.1:{livePort}")
            });
            var liveManager = new SystemProxyManager(Path.Combine(dir.Path, "backup-live.json"), liveBackend);
            Assert.False(liveManager.TryRepairStaleLocalProxy(out _));
            Assert.Equal("1", liveBackend.State.ProxyEnable.Value);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Repair_service_cleans_runtime_artifacts_checks_ports_and_reports_dns()
    {
        using var dir = new TemporaryDirectory("repair-service");
        var data = Path.Combine(dir.Path, "data");
        var runtime = Path.Combine(data, "runtime");
        Directory.CreateDirectory(runtime);
        File.WriteAllText(Path.Combine(runtime, "yamabiko.toml"), "test");
        var staleTest = Path.Combine(data, "runtime-tests", "run-1");
        Directory.CreateDirectory(staleTest);
        File.WriteAllText(Path.Combine(staleTest, "yamabiko.toml"), "test");
        var backend = new FakeBackend(new SystemProxyRegistryState(
            new ProxyRegistryValue(true, "Dword", "0"), ProxyRegistryValue.Missing, ProxyRegistryValue.Missing, ProxyRegistryValue.Missing));
        var manager = new SystemProxyManager(Path.Combine(data, "backup.json"), backend);
        var service = new ConnectionRepairService(data, manager, runtime, null,
            _ => Task.FromResult(true), () => new HashSet<int> { 1080, 1081 });

        var report = await service.RunAsync(engineActive: false);

        Assert.Equal(1, report.FixedCount);
        Assert.Equal(1, report.WarningCount);
        Assert.Equal(0, report.FailureCount);
        Assert.Equal(RepairItemStatus.Fixed, report.Items.Single(i => i.Name == "临时运行文件").Status);
        Assert.Contains("2 个", report.Items.Single(i => i.Name == "临时运行文件").Detail);
        Assert.Equal(RepairItemStatus.Warning, report.Items.Single(i => i.Name == "本地代理端口").Status);
        Assert.Equal(RepairItemStatus.Ok, report.Items.Single(i => i.Name == "DNS 解析").Status);
        Assert.Empty(Directory.GetFiles(runtime));
        Assert.False(Directory.Exists(staleTest));
        Assert.Contains("已修复", report.ToText());

        var skipped = await service.RunAsync(engineActive: true);
        Assert.Equal(RepairItemStatus.Skipped, skipped.Items.Single(i => i.Name == "系统代理").Status);
        Assert.Equal(RepairItemStatus.Skipped, skipped.Items.Single(i => i.Name == "临时运行文件").Status);
    }

    [Fact]
    public async Task Repair_service_reports_dns_failure_and_full_port_range_exhaustion()
    {
        using var dir = new TemporaryDirectory("repair-failures");
        var runtime = Path.Combine(dir.Path, "runtime");
        var backend = new FakeBackend(new SystemProxyRegistryState(
            new ProxyRegistryValue(true, "Dword", "0"), ProxyRegistryValue.Missing, ProxyRegistryValue.Missing, ProxyRegistryValue.Missing));
        var manager = new SystemProxyManager(Path.Combine(dir.Path, "backup.json"), backend);
        var service = new ConnectionRepairService(dir.Path, manager, runtime, null,
            _ => Task.FromResult(false), () => Enumerable.Range(1080, 11).ToHashSet());

        var report = await service.RunAsync(engineActive: false);

        Assert.Equal(2, report.FailureCount);
        Assert.Contains("全部被占用", report.Items.Single(i => i.Name == "本地代理端口").Detail);
        Assert.Contains("公开域名解析失败", report.Items.Single(i => i.Name == "DNS 解析").Detail);
        Assert.Contains("需处理", report.ToText());
    }

    [Fact]
    public async Task Repair_service_fixes_a_stale_proxy_when_idle()
    {
        using var dir = new TemporaryDirectory("repair-proxy");
        var port = FindFreeLocalProxyPort();
        var backend = new FakeBackend(new SystemProxyRegistryState(
            new ProxyRegistryValue(true, "Dword", "1"),
            new ProxyRegistryValue(true, "String", $"127.0.0.1:{port}"),
            new ProxyRegistryValue(true, "String", "<local>"),
            ProxyRegistryValue.Missing));
        var manager = new SystemProxyManager(Path.Combine(dir.Path, "backup.json"), backend);
        var service = new ConnectionRepairService(dir.Path, manager, Path.Combine(dir.Path, "runtime"), null,
            _ => Task.FromResult(true), () => Array.Empty<int>());

        var report = await service.RunAsync(engineActive: false);

        Assert.Equal(RepairItemStatus.Fixed, report.Items.Single(i => i.Name == "系统代理").Status);
        Assert.Contains("已关闭系统代理开关", report.Items.Single(i => i.Name == "系统代理").Detail);
        Assert.Equal("0", backend.State.ProxyEnable.Value);
    }

    private static int FindFreeLocalProxyPort()
    {
        for (var port = 1080; port <= 1090; port++)
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            try { listener.Start(); listener.Stop(); return port; }
            catch (SocketException) { }
        }
        throw new InvalidOperationException("No free local proxy port in test range 1080-1090.");
    }
}

public sealed class TimelineTests
{
    [Fact]
    public void Connection_timeline_bounds_samples_and_collapses_duplicate_events()
    {
        var timeline = new ConnectionTimeline { MaxSamples = 3, MaxEvents = 2 };
        var t0 = new DateTimeOffset(2026, 12, 25, 21, 0, 0, TimeSpan.FromHours(8));
        for (var i = 0; i < 5; i++)
            timeline.AddSample(new ConnectionSample(t0.AddSeconds(i * 2), 100 + i, i * 0.1, i * 10, i * 20));
        var samples = timeline.GetSamples();
        Assert.Equal(3, samples.Count);
        Assert.Equal(104, samples[^1].RttMs);
        Assert.Equal(samples[^1], timeline.LastSample);

        timeline.AddEvent(t0, "自动重连", "第 1/3 次");
        timeline.AddEvent(t0.AddMilliseconds(50), "自动重连", "第 1/3 次");
        Assert.Single(timeline.GetEvents());
        timeline.AddEvent(t0.AddSeconds(2), "异常", "核心退出");
        timeline.AddEvent(t0.AddSeconds(4), "故障切换", "主 → 备");
        var events = timeline.GetEvents();
        Assert.Equal(2, events.Count);
        Assert.Equal("异常", events[0].Kind);
        Assert.Equal("故障切换", events[1].Kind);
    }
}
