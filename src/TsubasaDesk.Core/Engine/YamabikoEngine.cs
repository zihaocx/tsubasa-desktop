using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TsubasaDesk.Core.Diagnostics;
using TsubasaDesk.Core.Models;
using TsubasaDesk.Core.Routing;
using TsubasaDesk.Core.Updates;

namespace TsubasaDesk.Core.Engine;

public enum EnginePhase { Idle, Starting, Running, Stopping, Faulted }

public sealed record EngineSnapshot(
    EnginePhase Phase,
    bool Secured,
    string ProxyAddress,
    string ControlVersion,
    double RttMs,
    double LossPercent,
    long BytesUp,
    long BytesDown,
    string Problem,
    string Error,
    DateTimeOffset? StartedAt,
    bool SmartRouting = false,
    EngineTelemetry? Telemetry = null,
    EngineConnectionMode ConnectionMode = EngineConnectionMode.SystemProxy)
{
    public bool TunActive => ConnectionMode == EngineConnectionMode.Tun && Phase == EnginePhase.Running && Secured;
}

/// <summary>
/// Supervises the bundled Yamabiko engine as a child process. It runs in
/// SOCKS5/HTTP local-proxy mode, so no Administrator rights or TUN adapter are
/// required for the MVP. The password is handed over only through the child's
/// environment; generated TOML contains no credentials.
/// </summary>
public sealed class YamabikoEngine : IEngineSession, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly string _binaryPath;
    private readonly string _runtimeDirectory;
    private readonly AppLog? _logSink;
    private readonly ConcurrentQueue<string> _log = new();
    private readonly HttpClient _http;
    private Process? _process;
    private SmartProxyServer? _router;
    private EnginePhase _phase = EnginePhase.Idle;
    private EngineStatus? _status;
    private string _proxyAddress = "";
    private string _controlUrl = "";
    private string _error = "";
    private string? _configPath;
    private DateTimeOffset? _startedAt;
    private long _generation;
    private bool _disposed;
    private EngineConnectionMode _connectionMode = EngineConnectionMode.SystemProxy;

    public string BinaryPath => _binaryPath;
    public bool IsActive { get { lock (_gate) return _phase is EnginePhase.Starting or EnginePhase.Running or EnginePhase.Stopping; } }
    public bool IsRunning { get { lock (_gate) return _phase is EnginePhase.Starting or EnginePhase.Running; } }
    public SmartProxyStats? RoutingStats { get { SmartProxyServer? router; lock (_gate) router = _router; return router?.Stats; } }
    public IReadOnlyDictionary<string, int> RuleHitCounts
    {
        get
        {
            SmartProxyServer? router;
            lock (_gate) router = _router;
            return router is null ? new Dictionary<string, int>() : router.RuleHitCounts;
        }
    }

    public YamabikoEngine(string binaryPath, string runtimeDirectory, AppLog? logSink = null)
    {
        _binaryPath = binaryPath;
        _runtimeDirectory = runtimeDirectory;
        _logSink = logSink;
        var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(1200) };
    }

    public EngineSnapshot Snapshot()
    {
        lock (_gate)
        {
            var stats = _status?.Stats;
            return new EngineSnapshot(
                _phase,
                _phase == EnginePhase.Running && stats?.Secured == true,
                _proxyAddress,
                _status?.Version ?? "",
                stats?.RttMs ?? 0,
                stats?.LossPercent ?? 0,
                stats?.BytesUp ?? 0,
                stats?.BytesDown ?? 0,
                _status?.Waiting?.Problem ?? "",
                _error,
                _startedAt,
                _router is not null,
                EngineTelemetry.FromStatus(_status),
                _connectionMode);
        }
    }

    public async Task StartAsync(TunnelProfile profile, RoutingRuleSet? customRules = null,
        EngineConnectionMode connectionMode = EngineConnectionMode.SystemProxy)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(profile);
        if (!File.Exists(_binaryPath)) throw new FileNotFoundException("找不到连接核心 yamabiko.exe。", _binaryPath);
        var problems = Networking.LinkCodec.Validate(profile);
        if (problems.Count > 0) throw new InvalidOperationException(problems[0]);
        if (EngineCompatibility.RequiresElevation(connectionMode, profile) && !WindowsElevation.IsProcessElevated())
            throw new InvalidOperationException("此连接需要管理员权限创建网络适配器或加载 WinDivert；请在管理员引擎模式中重试。");

        long generation;
        int publicPort, upstreamPort, controlPort;
        string configPath = Path.Combine(_runtimeDirectory, "yamabiko.toml");
        var controlSocketPath = EngineControlChannel.SocketPathForConfig(configPath);
        var routingMode = profile.EffectiveRoutingMode;
        // Global mode can expose the core's SOCKS/HTTP listener directly. Rule
        // and Direct modes need our local router to classify destinations.
        var smartRouting = connectionMode != EngineConnectionMode.Tun && routingMode != ProfileRoutingMode.Global;
        var rules = customRules ?? RoutingRuleSet.Empty;
        Process? process = null;
        SmartProxyServer? router = null;
        lock (_gate)
        {
            if (_phase is EnginePhase.Starting or EnginePhase.Running or EnginePhase.Stopping)
                throw new InvalidOperationException("已有连接正在运行或正在停止。");
            generation = ++_generation;
            _phase = EnginePhase.Starting;
            _status = null;
            _error = "";
            _startedAt = DateTimeOffset.UtcNow;
            _connectionMode = connectionMode;
            _proxyAddress = "";
            _log.Clear();
            while (_log.TryDequeue(out _)) { }
        }
        try
        {
            Directory.CreateDirectory(_runtimeDirectory);
            // A forced stop or crashed core can leave its Unix socket behind.
            TryDelete(controlSocketPath);
            publicPort = FindAvailablePort(1080, 1080..1090);
            upstreamPort = smartRouting ? FindAvailablePort(0, 0..1) : publicPort;
            controlPort = FindAvailablePort(0, 0..1);
            // The supervisor may launch either the bundled 314.75 core or an
            // older managed core selected by rollback. Version-dependent TOML
            // keeps both working without an extra user setting.
            var coreVersion = await EngineUpdateService.ProbeExecutableAsync(_binaryPath);
            var toml = YamabikoConfigBuilder.Build(profile, upstreamPort, controlPort, coreVersion,
                connectionMode, customRules);
            await File.WriteAllTextAsync(configPath, toml, new UTF8Encoding(false));

            var psi = new ProcessStartInfo(_binaryPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = _runtimeDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-config");
            psi.ArgumentList.Add(configPath);
            psi.Environment["TSUBASA_PASSWORD"] = profile.Password;

            process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            if (!process.Start()) throw new InvalidOperationException("无法启动连接核心。");
            lock (_gate)
            {
                if (generation != _generation)
                {
                    try { process.Kill(true); } catch { }
                    throw new OperationCanceledException("连接启动已被取消。");
                }
                _process = process;
                _configPath = configPath;
                _controlUrl = $"http://127.0.0.1:{controlPort}";
            }
            _ = PumpAsync(process.StandardOutput, generation);
            _ = PumpAsync(process.StandardError, generation);
            if (smartRouting)
            {
                // Interpose the smart router in front of the core's private
                // SOCKS listener. The public address stays on the usual port.
                router = new SmartProxyServer(publicPort, upstreamPort, RouteDatabase.Default, _logSink, routingMode, rules);
                await router.StartAsync();
                lock (_gate)
                {
                    if (generation != _generation)
                        throw new OperationCanceledException("连接启动已被取消。");
                    _router = router;
                    _proxyAddress = router.ListenAddress;
                }
                var modeDescription = routingMode == ProfileRoutingMode.Direct
                    ? "分流模式：全部直连，本地代理流量不会进入加密隧道"
                    : $"分流模式：规则分流（自定义规则 {rules.Rules.Count} 条 + 内置绕过大陆白名单；未命中默认经隧道）";
                _logSink?.Info($"{modeDescription}。本地混合代理 {router.ListenAddress}。");
            }
            else if (connectionMode != EngineConnectionMode.Tun)
            {
                lock (_gate)
                {
                    if (generation == _generation) _proxyAddress = $"127.0.0.1:{publicPort}";
                }
                _logSink?.Info("分流模式：全局代理，全部代理流量经隧道转发。");
            }
            else
            {
                _logSink?.Info("连接模式：TUN 全流量（管理员核心）；路由与 DNS 由 Yamabiko 管理。");
            }
            _ = MonitorAsync(process, generation, _controlUrl);
        }
        catch (Exception ex)
        {
            if (router is not null) { try { await router.DisposeAsync(); } catch { } }
            if (process is not null)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                try { if (!process.HasExited) await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
                try { process.Dispose(); } catch { }
            }
            TryDelete(configPath);
            TryDelete(controlSocketPath);
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _phase = EnginePhase.Faulted;
                    _error = ex is OperationCanceledException ? "" : $"无法启动连接核心：{ex.Message}";
                    _process = null;
                    _router = null;
                    _proxyAddress = "";
                    _connectionMode = EngineConnectionMode.SystemProxy;
                    _controlUrl = "";
                    _configPath = null;
                }
            }
            throw;
        }
    }

    private async Task PumpAsync(StreamReader reader, long generation)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                _logSink?.Core(line);
                lock (_gate) { if (generation != _generation) return; }
                _log.Enqueue(line);
                while (_log.Count > 160 && _log.TryDequeue(out _)) { }
            }
        }
        catch { /* Process teardown closes the pipe. */ }
    }

    private async Task MonitorAsync(Process process, long generation, string baseUrl)
    {
        try
        {
            while (true)
            {
                lock (_gate)
                {
                    if (_generation != generation || _phase == EnginePhase.Stopping) return;
                }
                if (process.HasExited) break;
                try
                {
                    using var response = await _http.GetAsync(baseUrl + "/status");
                    if (response.IsSuccessStatusCode)
                    {
                        var json = await response.Content.ReadAsStringAsync();
                        var parsed = JsonSerializer.Deserialize<EngineStatus>(json);
                        if (parsed is not null)
                        {
                            lock (_gate)
                            {
                                if (_generation != generation || _phase == EnginePhase.Stopping) return;
                                _status = parsed;
                                if (_phase == EnginePhase.Starting) _phase = EnginePhase.Running;
                            }
                        }
                    }
                }
                catch (Exception) when (!process.HasExited) { /* Control plane is not up yet. */ }
                catch (Exception) { break; }
                await Task.Delay(280);
            }

            int exitCode = -1;
            try { exitCode = process.ExitCode; } catch { }
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); exitCode = process.ExitCode; } catch { }
            bool faulted = false;
            SmartProxyServer? routerToStop;
            lock (_gate)
            {
                if (_generation == generation && _phase is EnginePhase.Starting or EnginePhase.Running)
                {
                    _phase = EnginePhase.Faulted;
                    var tail = _log.Reverse().FirstOrDefault(l => !l.Contains("password", StringComparison.OrdinalIgnoreCase)) ?? "";
                    _error = $"连接核心已退出（代码 {exitCode}）。" + (string.IsNullOrWhiteSpace(tail) ? "" : $" {TrimLine(tail)}");
                    _status = null;
                    _proxyAddress = "";
                    routerToStop = _router;
                    _router = null;
                    faulted = true;
                }
                else routerToStop = null;
            }
            if (faulted)
            {
                var failure = Snapshot().Error;
                if (!string.IsNullOrWhiteSpace(failure)) _logSink?.Error(failure);
                if (routerToStop is not null) { try { await routerToStop.DisposeAsync(); } catch { } }
                TryDeleteRuntimeConfig();
            }
        }
        catch { /* Never surface background observer exceptions. */ }
    }

    public async Task StopAsync()
    {
        Process? process;
        SmartProxyServer? router;
        string controlUrl;
        string? configPath;
        long generation;
        SmartProxyServer? orphanRouter = null;
        bool alreadyIdle = false;
        lock (_gate)
        {
            process = _process;
            router = _router;
            _router = null;
            controlUrl = _controlUrl;
            configPath = _configPath;
            generation = _generation;
            if (process is null || _phase is EnginePhase.Idle or EnginePhase.Faulted)
            {
                _status = null;
                _phase = EnginePhase.Idle;
                _proxyAddress = "";
                _controlUrl = "";
                orphanRouter = router;
                alreadyIdle = true;
            }
            else _phase = EnginePhase.Stopping;
        }
        if (alreadyIdle)
        {
            if (orphanRouter is not null) { try { await orphanRouter.DisposeAsync(); } catch { } }
            return;
        }

        // Stop accepting new local clients immediately; existing connections
        // are closed by the core teardown below and the router's cancellation.
        var runningProcess = process!;
        var routerStop = router is not null ? router.DisposeAsync().AsTask() : Task.CompletedTask;
        var quitViaSocket = false;
        if (!runningProcess.HasExited && configPath is not null)
        {
            var socketPath = EngineControlChannel.SocketPathForConfig(configPath);
            if (File.Exists(socketPath))
                quitViaSocket = await EngineControlChannel.TryQuitViaSocketAsync(socketPath);
        }
        if (!quitViaSocket && !runningProcess.HasExited && !string.IsNullOrEmpty(controlUrl))
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, controlUrl + "/quit");
                using var cts = new CancellationTokenSource(900);
                using var _ = await _http.SendAsync(request, cts.Token);
            }
            catch { /* Tear down below. */ }
        }
        try
        {
            if (!runningProcess.HasExited) await runningProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(1800));
        }
        catch { }
        try { if (!runningProcess.HasExited) runningProcess.Kill(entireProcessTree: true); } catch { }
        try { if (!runningProcess.HasExited) await runningProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        try { runningProcess.Dispose(); } catch { }

        string? config;
        lock (_gate)
        {
            if (_generation == generation)
            {
                _generation++;
                _phase = EnginePhase.Idle;
                _process = null;
                _status = null;
                _proxyAddress = "";
                _controlUrl = "";
                _error = "";
                _startedAt = null;
            }
            config = _configPath;
            _configPath = null;
        }
        try { await routerStop; } catch { }
        TryDelete(config);
        if (configPath is not null) TryDelete(EngineControlChannel.SocketPathForConfig(configPath));
    }

    private void TryDeleteRuntimeConfig()
    {
        string? path;
        lock (_gate)
        {
            path = _configPath;
            _configPath = null;
        }
        TryDelete(path);
        if (path is not null) TryDelete(EngineControlChannel.SocketPathForConfig(path));
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { File.Delete(path); } catch { }
    }

    private static string TrimLine(string line)
    {
        // Only a short, single-line diagnostic is shown in the UI.
        var clean = new string(line.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length > 180 ? clean[..180] + "…" : clean;
    }

    private static int FindAvailablePort(int preferred, Range search)
    {
        if (preferred > 0)
            for (var port = search.Start.Value; port <= search.End.Value; port++)
                if (IsFree(port)) return port;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var actual = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return actual;
    }

    private static bool IsFree(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try { listener.Start(); listener.Stop(); return true; }
        catch (SocketException) { return false; }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await StopAsync(); } catch { }
        _http.Dispose();
    }
}
