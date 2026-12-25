using TsubasaDesk.Core.Diagnostics;

namespace TsubasaDesk.Tests;

public sealed class DiagnosticReportTests
{
    [Fact]
    public void Report_contains_actionable_sections_and_redacts_credentials_endpoints_and_user_paths()
    {
        const string nodeName = "私人节点";
        const string host = "vpn.secret-host.example";
        const string endpoint = host + ":443";
        const string sni = "www.secret-sni.example";
        const string password = "SuperSecretPass987";
        const string githubToken = "github_pat_11ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var log = string.Join("\n", new[]
        {
            "2026-12-25 13:00:00.000 +08:00 [INFO] 正在连接节点「私人节点」→ vpn.secret-host.example:443",
            $"2026-12-25 13:00:01.000 +08:00 [CORE] password={password} tsubasa://{password}@{endpoint}?look=quic#私人节点",
            $"2026-12-25 13:00:02.000 +08:00 [ERROR] {githubToken} refused",
            "2026-12-25 13:00:03.000 +08:00 [INFO] 数据目录 C:\\Users\\Administrator\\AppData\\Local\\TsubasaDesk",
            $"2026-12-25 13:00:04.000 +08:00 [INFO] socks=127.0.0.1:1080 remote=203.0.113.55 ipv6=[2001:db8::1]:443 sni={sni}"
        });

        var report = DiagnosticReportBuilder.Build(new DiagnosticReportInput
        {
            AppVersion = "0.7.0",
            GeneratedAt = new DateTimeOffset(2026, 12, 25, 13, 10, 0, TimeSpan.FromHours(8)),
            DataDirectory = @"C:\Users\Administrator\AppData\Local\TsubasaDesk",
            EngineBinaryPath = @"F:\TsubasaDesk-win-x64\engine\yamabiko.exe",
            EngineBinaryExists = true,
            EnginePhase = "Running",
            Secured = true,
            CoreVersion = "310.34",
            ProxyAddress = "127.0.0.1:1080",
            SmartRouting = true,
            RttMs = 41.5,
            LossPercent = 0.5,
            BytesUp = 1234,
            BytesDown = 5678,
            NodeCount = 2,
            NodeConfiguration = "传输 UDP, 流量伪装 QUIC, FEC 开启(Gen=16, Min=0), HARQ 开启, 并发路径 4",
            AutoReconnectEnabled = true,
            AutoReconnectAttempt = 1,
            AutoConnectOnStartup = true,
            LaunchAtStartup = true,
            Theme = "深色",
            CloseAction = "最小化到系统托盘",
            SystemProxyManaged = true,
            SystemProxyMessage = "Windows 系统代理已接管",
            LocalProxyReachable = true,
            NetworkAvailable = true,
            Networks = ["Wireless80211 × 1"],
            SensitiveValues = [nodeName, endpoint, host, sni],
            LogTail = log
        });

        Assert.Contains("Tsubasa Desk 诊断报告", report);
        Assert.Contains("应用版本：0.7.0", report);
        Assert.Contains("[检查摘要]", report);
        Assert.Contains("加密隧道：已就绪", report);
        Assert.Contains("本地代理：可连接", report);
        Assert.Contains("自动重连：已开启 · 已尝试 1/3 次", report);
        Assert.Contains("节点配置摘要：传输 UDP, 流量伪装 QUIC", report);
        Assert.Contains("socks=127.0.0.1:1080", report);
        Assert.DoesNotContain(nodeName, report);
        Assert.DoesNotContain(host, report);
        Assert.DoesNotContain(endpoint, report);
        Assert.DoesNotContain(sni, report);
        Assert.DoesNotContain(password, report);
        Assert.DoesNotContain(githubToken, report);
        Assert.DoesNotContain("Administrator", report);
        Assert.DoesNotContain("203.0.113.55", report);
        Assert.DoesNotContain("2001:db8::1", report);
        Assert.Contains("<已隐藏>", report);
        Assert.Contains("<IP>", report);
        Assert.Contains("<用户>", report);
        Assert.Contains("<GitHub-Token-已隐藏>", report);
    }

    [Fact]
    public void Report_handles_empty_and_disconnected_state_without_losing_neutral_fields()
    {
        var report = DiagnosticReportBuilder.Build(new DiagnosticReportInput
        {
            AppVersion = "0.7.0",
            DataDirectory = "/tmp/tsubasa",
            EnginePhase = "Idle",
            NodeCount = 0,
            AutoReconnectEnabled = false,
            Theme = "浅色",
            CloseAction = "直接退出"
        });

        Assert.Contains("连接核心：未运行或未找到", report);
        Assert.Contains("加密隧道：未连接", report);
        Assert.Contains("本地代理：未检查（隧道未就绪）", report);
        Assert.Contains("自动重连：已关闭", report);
        Assert.Contains("当前节点配置摘要：无可用节点", report);
        Assert.Contains("（暂无日志）", report);
        Assert.Throws<ArgumentNullException>(() => DiagnosticReportBuilder.Build(null!));
    }

    [Fact]
    public void Redactor_masks_quoted_secrets_links_and_tokens_but_keeps_loopback_proxy_and_plain_text()
    {
        var input = "password=abc123 {\"token\":\"xyz789\"} tsubasa://p@h:1?x#n github_pat_11AAAA local 127.0.0.1:1080 remote 198.51.100.9 C:\\Users\\Alice\\AppData";

        var clean = DiagnosticRedactor.Sanitize(input);

        Assert.Contains("password=<已隐藏>", clean);
        Assert.Contains("\"token\":\"<已隐藏>\"", clean);
        Assert.Contains("tsubasa://<已隐藏>", clean);
        Assert.Contains("<GitHub-Token-已隐藏>", clean);
        Assert.Contains("127.0.0.1:1080", clean);
        Assert.Contains("remote <IP>", clean);
        Assert.Contains(@"C:\Users\<用户>\AppData", clean);
        Assert.DoesNotContain("abc123", clean);
        Assert.DoesNotContain("xyz789", clean);
        Assert.DoesNotContain("github_pat_", clean);
        Assert.DoesNotContain("198.51.100.9", clean);
        Assert.DoesNotContain("Alice", clean);
        Assert.Equal("", DiagnosticRedactor.Sanitize(null));
        Assert.Equal("普通文本 123", DiagnosticRedactor.Sanitize("普通文本 123"));
    }
}
