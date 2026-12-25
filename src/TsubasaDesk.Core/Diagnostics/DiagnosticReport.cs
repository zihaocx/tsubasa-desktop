using System.Text;
using System.Text.RegularExpressions;
using TsubasaDesk.Core.Networking;

namespace TsubasaDesk.Core.Diagnostics;

/// <summary>Plain, already-collected diagnostics inputs. The builder removes node names, endpoints and credentials.</summary>
public sealed class DiagnosticReportInput
{
    public string AppVersion { get; init; } = "";
    public DateTimeOffset GeneratedAt { get; init; } = DateTimeOffset.Now;
    public string DataDirectory { get; init; } = "";
    public string EngineBinaryPath { get; init; } = "";
    public bool EngineBinaryExists { get; init; }
    public string EnginePhase { get; init; } = "";
    public bool Secured { get; init; }
    public string CoreVersion { get; init; } = "";
    public string ProxyAddress { get; init; } = "";
    public bool SmartRouting { get; init; }
    public double RttMs { get; init; }
    public double LossPercent { get; init; }
    public long BytesUp { get; init; }
    public long BytesDown { get; init; }
    public string Problem { get; init; } = "";
    public string Error { get; init; } = "";
    public int NodeCount { get; init; }
    public string NodeConfiguration { get; init; } = "";
    public bool AutoReconnectEnabled { get; init; }
    public int AutoReconnectAttempt { get; init; }
    public bool AutoConnectOnStartup { get; init; }
    public bool LaunchAtStartup { get; init; }
    public string Theme { get; init; } = "";
    public string CloseAction { get; init; } = "";
    public bool SystemProxyManaged { get; init; }
    public string SystemProxyMessage { get; init; } = "";
    public bool? LocalProxyReachable { get; init; }
    public bool NetworkAvailable { get; init; }
    public IReadOnlyList<string> Networks { get; init; } = [];
    public IReadOnlyList<string> SensitiveValues { get; init; } = [];
    public string LogTail { get; init; } = "";
}

/// <summary>Builds a shareable diagnostic report with privacy redaction applied before formatting.</summary>
public static class DiagnosticReportBuilder
{
    public static string Build(DiagnosticReportInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        string Clean(string? value) => DiagnosticRedactor.Sanitize(value ?? "", input.SensitiveValues);
        string OnOff(bool value) => value ? "开启" : "关闭";

        var coreReady = input.EngineBinaryExists && input.EnginePhase is "Running" or "Starting";
        var secured = input.EnginePhase == "Running" && input.Secured;
        var proxyReachable = input.LocalProxyReachable switch
        {
            true => "可连接",
            false => "不可连接",
            null => "未检查（隧道未就绪）"
        };

        var sb = new StringBuilder();
        sb.AppendLine("Tsubasa Desk 诊断报告");
        sb.AppendLine("======================");
        sb.AppendLine($"生成时间：{input.GeneratedAt:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"应用版本：{Clean(input.AppVersion)}");
        sb.AppendLine("说明：报告已脱敏，不包含节点名称、节点地址、密码、分享链接或 Windows 用户名。");
        sb.AppendLine();
        sb.AppendLine("[检查摘要]");
        sb.AppendLine($"- 连接核心：{(coreReady ? $"正常{(string.IsNullOrWhiteSpace(input.CoreVersion) ? "" : $" · v{Clean(input.CoreVersion)}")}" : "未运行或未找到")}");
        sb.AppendLine($"- 加密隧道：{(secured ? "已就绪" : input.EnginePhase == "Running" ? "尚未就绪（握手或重连中）" : input.EnginePhase == "Starting" ? "正在启动" : "未连接")}");
        sb.AppendLine($"- 本地代理：{proxyReachable}");
        sb.AppendLine($"- 系统代理：{(input.SystemProxyManaged ? "已由 Tsubasa 接管" : "未接管")}");
        sb.AppendLine($"- 网络环境：{(input.NetworkAvailable ? "可用" : "不可用")}");
        sb.AppendLine($"- 自动重连：{(input.AutoReconnectEnabled ? $"已开启{(input.AutoReconnectAttempt > 0 ? $" · 已尝试 {input.AutoReconnectAttempt}/{AutoReconnectPolicy.MaxAttempts} 次" : "")}" : "已关闭")}");
        sb.AppendLine();

        sb.AppendLine("[应用与设置]");
        sb.AppendLine($"主题：{Clean(input.Theme)}");
        sb.AppendLine($"关闭窗口行为：{Clean(input.CloseAction)}");
        sb.AppendLine($"开机自启动：{OnOff(input.LaunchAtStartup)}");
        sb.AppendLine($"开机自动连接：{OnOff(input.AutoConnectOnStartup)}");
        sb.AppendLine($"数据目录：{Clean(input.DataDirectory)}");
        sb.AppendLine($"核心文件存在：{(input.EngineBinaryExists ? "是" : "否")}");
        sb.AppendLine($"核心路径：{Clean(input.EngineBinaryPath)}");
        sb.AppendLine();

        sb.AppendLine("[连接状态]");
        sb.AppendLine($"阶段：{Clean(input.EnginePhase)}");
        sb.AppendLine($"加密状态：{(input.Secured ? "已加密连通" : "未连通")}");
        sb.AppendLine($"核心版本：{Clean(string.IsNullOrWhiteSpace(input.CoreVersion) ? "未知" : input.CoreVersion)}");
        sb.AppendLine($"本地代理：{Clean(input.ProxyAddress)}");
        sb.AppendLine($"智能分流（绕过大陆）：{OnOff(input.SmartRouting)}");
        sb.AppendLine($"延迟 / 丢包：{input.RttMs:0.0} ms / {input.LossPercent:0.0}%");
        sb.AppendLine($"累计流量：上行 {input.BytesUp} 字节，下行 {input.BytesDown} 字节");
        sb.AppendLine($"核心等待问题：{(string.IsNullOrWhiteSpace(input.Problem) ? "无" : Clean(input.Problem))}");
        sb.AppendLine($"核心错误：{(string.IsNullOrWhiteSpace(input.Error) ? "无" : Clean(input.Error))}");
        sb.AppendLine($"系统代理状态说明：{(string.IsNullOrWhiteSpace(input.SystemProxyMessage) ? "无" : Clean(input.SystemProxyMessage))}");
        sb.AppendLine($"节点数量：{input.NodeCount}");
        sb.AppendLine($"当前节点配置摘要：{(string.IsNullOrWhiteSpace(input.NodeConfiguration) ? "无可用节点" : Clean(input.NodeConfiguration))}");
        sb.AppendLine();

        sb.AppendLine("[网络接口]");
        sb.AppendLine($"网络可用：{(input.NetworkAvailable ? "是" : "否")}");
        if (input.Networks.Count == 0) sb.AppendLine("活动接口：无");
        else foreach (var network in input.Networks) sb.AppendLine($"活动接口：{Clean(network)}");
        sb.AppendLine();

        sb.AppendLine("[自动重连状态]");
        sb.AppendLine($"已启用：{(input.AutoReconnectEnabled ? "是" : "否")}");
        sb.AppendLine($"本轮失败计数：{input.AutoReconnectAttempt}/{AutoReconnectPolicy.MaxAttempts}");
        sb.AppendLine($"健康检查：每 {AutoReconnectPolicy.HealthCheckInterval.TotalSeconds:0} 秒定时检查，连续 {AutoReconnectPolicy.HealthFailureThreshold} 次失败触发重连");
        sb.AppendLine($"握手超时阈值：{AutoReconnectPolicy.HandshakeTimeout.TotalSeconds:0} 秒");
        sb.AppendLine();

        sb.AppendLine("[最近日志（已脱敏）]");
        var tail = Clean(input.LogTail).Trim();
        sb.AppendLine(string.IsNullOrEmpty(tail) ? "（暂无日志）" : tail);
        sb.AppendLine();
        sb.AppendLine("—— 报告结束 ——");
        return sb.ToString();
    }
}

/// <summary>Defensive redaction for logs and diagnostics. Never returns raw secret-like values.</summary>
public static class DiagnosticRedactor
{
    private static readonly Regex LinkPattern = new(
        @"tsubasa(?:\+(?:quic|tls))?://\S+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SecretPattern = new(
        @"((?:password|passwd|token|authorization|secret|psk|sni)\s*[=:]\s*)[^\s,;}\]]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex QuotedSecretPattern = new(
        @"(""(?:password|passwd|token|authorization|secret|psk)""\s*:\s*"")[^""]*("")",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex GitHubTokenPattern = new(
        @"\b(?:github_pat_[A-Za-z0-9_]+|gh[pousr]_[A-Za-z0-9]+)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex UserPathPattern = new(
        @"(?i)([A-Z]:\\Users\\)[^\\\s""']+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Ipv4Pattern = new(
        @"\b(?:\d{1,3}\.){3}\d{1,3}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BracketedIpv6Pattern = new(
        @"\[(?=[0-9A-Fa-f:]*:[0-9A-Fa-f:]*:)[0-9A-Fa-f:]+\](?::\d+)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string Sanitize(string? text, IEnumerable<string>? sensitiveValues = null)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var result = text;
        if (sensitiveValues is not null)
        {
            foreach (var raw in sensitiveValues
                         .Where(v => !string.IsNullOrWhiteSpace(v))
                         .Select(v => v.Trim())
                         .Where(v => v.Length >= 2)
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .OrderByDescending(v => v.Length))
            {
                var escaped = Regex.Escape(raw);
                result = Regex.Replace(result, escaped, "<已隐藏>",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
        }

        result = LinkPattern.Replace(result, "tsubasa://<已隐藏>");
        result = SecretPattern.Replace(result, m => m.Groups[1].Value + "<已隐藏>");
        result = QuotedSecretPattern.Replace(result, m => m.Groups[1].Value + "<已隐藏>" + m.Groups[2].Value);
        result = GitHubTokenPattern.Replace(result, "<GitHub-Token-已隐藏>");
        result = UserPathPattern.Replace(result, m => m.Groups[1].Value + "<用户>");
        result = Ipv4Pattern.Replace(result, m => m.Value == "127.0.0.1" ? m.Value : "<IP>");
        result = BracketedIpv6Pattern.Replace(result, "<IPv6>");
        return result;
    }
}
