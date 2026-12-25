using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using TsubasaDesk.Core.Networking;

namespace TsubasaDesk.Core.Diagnostics;

public enum RepairItemStatus
{
    Ok,
    Fixed,
    Warning,
    Failed,
    Skipped
}

public sealed record RepairItem(string Name, RepairItemStatus Status, string Detail);

public sealed record RepairReport(DateTimeOffset Time, IReadOnlyList<RepairItem> Items)
{
    public int FixedCount => Items.Count(i => i.Status == RepairItemStatus.Fixed);
    public int FailureCount => Items.Count(i => i.Status == RepairItemStatus.Failed);
    public int WarningCount => Items.Count(i => i.Status == RepairItemStatus.Warning);

    public string ToText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Tsubasa Desk 一键修复结果 · {Time:yyyy-MM-dd HH:mm:ss zzz}");
        foreach (var item in Items)
        {
            var tag = item.Status switch
            {
                RepairItemStatus.Fixed => "已修复",
                RepairItemStatus.Warning => "提示",
                RepairItemStatus.Failed => "需处理",
                RepairItemStatus.Skipped => "已跳过",
                _ => "正常"
            };
            sb.AppendLine($"[{tag}] {item.Name}：{item.Detail}");
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Safe local maintenance checks: restore stale proxy state, remove leftover
/// runtime files, verify the local proxy port range, and probe DNS.
/// It never edits remote proxy servers, other processes, or network adapter settings.
/// </summary>
public sealed class ConnectionRepairService
{
    private readonly string _dataDirectory;
    private readonly string _runtimeDirectory;
    private readonly SystemProxyManager _proxy;
    private readonly AppLog? _log;
    private readonly Func<CancellationToken, Task<bool>> _dnsProbe;
    private readonly Func<IReadOnlyCollection<int>> _loopbackListeners;

    public ConnectionRepairService(string dataDirectory, SystemProxyManager proxy, string runtimeDirectory,
        AppLog? log = null, Func<CancellationToken, Task<bool>>? dnsProbe = null,
        Func<IReadOnlyCollection<int>>? loopbackListeners = null)
    {
        _dataDirectory = Path.GetFullPath(dataDirectory ?? throw new ArgumentNullException(nameof(dataDirectory)));
        _proxy = proxy ?? throw new ArgumentNullException(nameof(proxy));
        _runtimeDirectory = Path.GetFullPath(runtimeDirectory ?? throw new ArgumentNullException(nameof(runtimeDirectory)));
        _log = log;
        _dnsProbe = dnsProbe ?? DefaultDnsProbeAsync;
        _loopbackListeners = loopbackListeners ?? DefaultLoopbackListeners;
    }

    public async Task<RepairReport> RunAsync(bool engineActive, CancellationToken cancellationToken = default)
    {
        var items = new List<RepairItem>();

        // 1. System proxy leftovers. While connected, the active session owns it.
        if (engineActive)
        {
            items.Add(new RepairItem("系统代理", RepairItemStatus.Skipped, "当前连接进行中，系统代理由活动会话管理，未执行残留清理。"));
        }
        else
        {
            var fixedProxy = _proxy.TryRepairStaleLocalProxy(out var proxyMessage);
            var proxyStatus = fixedProxy ? RepairItemStatus.Fixed
                : proxyMessage.Contains("失败", StringComparison.Ordinal) ? RepairItemStatus.Failed
                : RepairItemStatus.Ok;
            items.Add(new RepairItem("系统代理", proxyStatus, proxyMessage));
        }

        // 2. Runtime files from an interrupted session.
        if (engineActive)
        {
            items.Add(new RepairItem("临时运行文件", RepairItemStatus.Skipped, "当前连接使用中的运行文件保持不动。"));
        }
        else
        {
            var removed = CleanupRuntimeArtifacts();
            items.Add(removed > 0
                ? new RepairItem("临时运行文件", RepairItemStatus.Fixed, $"已清理 {removed} 个残留临时文件或检测目录。")
                : new RepairItem("临时运行文件", RepairItemStatus.Ok, "未发现残留的临时运行配置。"));
        }

        // 3. Local proxy port range 1080-1090 (same range YamabikoEngine chooses from).
        var listeners = _loopbackListeners().ToHashSet();
        var occupied = Enumerable.Range(1080, 11).Where(listeners.Contains).ToList();
        var free = Enumerable.Range(1080, 11).Where(port => !listeners.Contains(port)).ToList();
        if (engineActive)
        {
            items.Add(occupied.Count > 0
                ? new RepairItem("本地代理端口", RepairItemStatus.Ok, $"当前回环监听：{string.Join("、", occupied)}。")
                : new RepairItem("本地代理端口", RepairItemStatus.Warning, "当前连接尚未发现回环监听端口，核心可能仍在启动或握手。"));
        }
        else if (free.Count == 0)
        {
            items.Add(new RepairItem("本地代理端口", RepairItemStatus.Failed, "本地端口 1080–1090 全部被占用；请关闭占用程序后重试连接。"));
        }
        else if (occupied.Count > 0)
        {
            items.Add(new RepairItem("本地代理端口", RepairItemStatus.Warning,
                $"1080–1090 中 {string.Join("、", occupied)} 已被占用；连接时会自动改用空闲端口（如 {free[0]}）。"));
        }
        else
        {
            items.Add(new RepairItem("本地代理端口", RepairItemStatus.Ok, "本地端口 1080–1090 空闲可用。"));
        }

        // 4. DNS resolution probe (no adapter or DNS server settings are modified).
        bool dnsOk;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            dnsOk = await _dnsProbe(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { dnsOk = false; }
        catch (Exception) { dnsOk = false; }
        items.Add(dnsOk
            ? new RepairItem("DNS 解析", RepairItemStatus.Ok, "公开域名解析正常。")
            : new RepairItem("DNS 解析", RepairItemStatus.Failed, "公开域名解析失败；请检查本机网络、适配器 DNS 或稍后重试（修复不会自动修改系统 DNS）。"));

        if (cancellationToken.IsCancellationRequested) cancellationToken.ThrowIfCancellationRequested();
        var report = new RepairReport(DateTimeOffset.Now, items);
        _log?.Info($"一键修复完成：已修复 {report.FixedCount} 项，提示 {report.WarningCount} 项，需处理 {report.FailureCount} 项。");
        return report;
    }

    private int CleanupRuntimeArtifacts()
    {
        var removed = 0;
        try
        {
            if (Directory.Exists(_runtimeDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(_runtimeDirectory))
                {
                    try { File.Delete(file); removed++; } catch { }
                }
            }
        }
        catch { }
        var testsDirectory = Path.Combine(_dataDirectory, "runtime-tests");
        try
        {
            if (Directory.Exists(testsDirectory))
            {
                foreach (var directory in Directory.EnumerateDirectories(testsDirectory))
                {
                    try { Directory.Delete(directory, recursive: true); removed++; } catch { }
                }
            }
        }
        catch { }
        return removed;
    }

    private static async Task<bool> DefaultDnsProbeAsync(CancellationToken cancellationToken)
    {
        var tasks = new[]
        {
            Dns.GetHostAddressesAsync("www.baidu.com", cancellationToken),
            Dns.GetHostAddressesAsync("www.example.com", cancellationToken)
        };
        var success = 0;
        foreach (var task in tasks)
        {
            try
            {
                var addresses = await task.ConfigureAwait(false);
                if (addresses.Length > 0) success++;
            }
            catch (Exception) { }
        }
        return success > 0;
    }

    private static IReadOnlyCollection<int> DefaultLoopbackListeners()
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Where(endpoint => IPAddress.IsLoopback(endpoint.Address))
                .Select(endpoint => endpoint.Port)
                .ToHashSet();
        }
        catch { return Array.Empty<int>(); }
    }
}
