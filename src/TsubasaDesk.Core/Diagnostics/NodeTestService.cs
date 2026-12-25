using System.Diagnostics;
using TsubasaDesk.Core.Engine;
using TsubasaDesk.Core.Models;
using TsubasaDesk.Core.Networking;

namespace TsubasaDesk.Core.Diagnostics;

public sealed record NodeTestResult(
    string ProfileId,
    string Name,
    bool Success,
    double LatencyMs,
    double LossPercent,
    string ExitIp,
    string Message,
    TimeSpan Elapsed);

/// <summary>
/// Measures a node in an isolated core process. It never changes system proxy
/// settings and always stops the core and deletes its runtime configuration.
/// </summary>
public sealed class NodeTestService
{
    private readonly string _dataDirectory;
    private readonly string _engineBinary;
    private readonly TimeSpan _connectTimeout;
    private readonly EgressIpProbe _egress = new();

    public NodeTestService(string dataDirectory, string? engineBinary = null, TimeSpan? connectTimeout = null)
    {
        _dataDirectory = string.IsNullOrWhiteSpace(dataDirectory)
            ? throw new ArgumentException("Data directory is required.", nameof(dataDirectory))
            : dataDirectory;
        _engineBinary = string.IsNullOrWhiteSpace(engineBinary)
            ? Path.Combine(AppContext.BaseDirectory, "engine", "yamabiko.exe")
            : engineBinary;
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(12);
        if (_connectTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(connectTimeout));
    }

    public async Task<NodeTestResult> TestOneAsync(TunnelProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var stopwatch = Stopwatch.StartNew();
        if (!File.Exists(_engineBinary))
            return Failure(profile, stopwatch, null, null, "找不到连接核心 yamabiko.exe");
        var runtime = Path.Combine(_dataDirectory, "runtime-tests", Guid.NewGuid().ToString("N"));
        YamabikoEngine? engine = null;
        try
        {
            engine = new YamabikoEngine(_engineBinary, runtime);
            await engine.StartAsync(profile.Clone()).WaitAsync(cancellationToken);
            EngineSnapshot snapshot;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                snapshot = engine.Snapshot();
                if (snapshot.Phase == EnginePhase.Faulted)
                    return Failure(profile, stopwatch, null, null,
                        string.IsNullOrWhiteSpace(snapshot.Error) ? "连接失败" : snapshot.Error);
                if (snapshot.Phase == EnginePhase.Running && snapshot.Secured) break;
                if (stopwatch.Elapsed >= _connectTimeout)
                    return Failure(profile, stopwatch, null, null,
                        $"连接超时（{_connectTimeout.TotalSeconds:0} 秒内未完成握手）");
                await Task.Delay(120, cancellationToken);
            }

            // Let the core emit at least one statistics sample so RTT/loss are meaningful.
            var statsDeadline = stopwatch.Elapsed + TimeSpan.FromSeconds(2.5);
            while (stopwatch.Elapsed < statsDeadline)
            {
                await Task.Delay(120, cancellationToken);
                snapshot = engine.Snapshot();
                if (snapshot.Phase == EnginePhase.Faulted)
                    return Failure(profile, stopwatch, null, null,
                        string.IsNullOrWhiteSpace(snapshot.Error) ? "连接核心在测速期间退出" : snapshot.Error);
                if (snapshot.RttMs > 0) break;
            }

            string exitIp = "";
            try { exitIp = await _egress.QueryAsync(snapshot.ProxyAddress, cancellationToken) ?? ""; }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { }
            var final = engine.Snapshot();
            if (final.Phase == EnginePhase.Faulted)
                return Failure(profile, stopwatch, null, null,
                    string.IsNullOrWhiteSpace(final.Error) ? "连接核心在测速期间退出" : final.Error);
            return new NodeTestResult(profile.Id, profile.Name, true, snapshot.RttMs, snapshot.LossPercent,
                exitIp, string.IsNullOrEmpty(exitIp) ? "隧道可用，出口 IP 未获取" : "连接正常", stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Failure(profile, stopwatch, null, null, ex.Message);
        }
        finally
        {
            if (engine is not null)
            {
                try { await engine.StopAsync(); } catch { }
                try { await engine.DisposeAsync(); } catch { }
            }
            try { if (Directory.Exists(runtime)) Directory.Delete(runtime, recursive: true); } catch { }
        }
    }

    private static NodeTestResult Failure(TunnelProfile profile, Stopwatch stopwatch, double? latency,
        double? loss, string message) =>
        new(profile.Id, profile.Name, false, latency ?? 0, loss ?? 0, "", message, stopwatch.Elapsed);
}
