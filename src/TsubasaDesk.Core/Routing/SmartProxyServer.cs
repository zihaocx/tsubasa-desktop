using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TsubasaDesk.Core.Diagnostics;

namespace TsubasaDesk.Core.Routing;

public sealed record SmartProxyStats(int DirectConnections, int ProxiedConnections, int FailedConnections, int ActiveConnections);

/// <summary>
/// Loopback-only mixed HTTP/SOCKS5 front end. Destinations selected as Direct
/// are dialled locally; everything else is handed to Yamabiko's SOCKS5
/// listener so DNS and traffic leave through the remote exit. It never
/// intercepts TLS and never changes Windows routes or the system DNS.
/// </summary>
public sealed class SmartProxyServer : IAsyncDisposable
{
    private const int MaxHttpHeaderBytes = 32 * 1024;
    private readonly int _requestedPort;
    private readonly int _upstreamPort;
    private readonly RouteDatabase _routes;
    private readonly AppLog? _logSink;
    private readonly ProfileRoutingMode _mode;
    private readonly RoutingRuleSet _customRules;
    private readonly ConcurrentDictionary<string, int> _ruleHits = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, TcpClient> _clients = new();
    private readonly ConcurrentDictionary<long, Task> _sessions = new();
    private readonly CancellationTokenSource _stop = new();
    private TcpListener? _listener;
    private Task? _acceptLoop;
    private long _nextSession;
    private long _directConnections;
    private long _proxiedConnections;
    private long _failedConnections;
    private int _stopped;

    public int ListenPort { get; private set; }
    public string ListenAddress => $"127.0.0.1:{ListenPort}";
    public string UpstreamAddress => $"127.0.0.1:{_upstreamPort}";
    public ProfileRoutingMode RoutingMode => _mode;
    public IReadOnlyDictionary<string, int> RuleHitCounts => new Dictionary<string, int>(_ruleHits, StringComparer.Ordinal);
    public SmartProxyStats Stats => new(
        (int)Interlocked.Read(ref _directConnections),
        (int)Interlocked.Read(ref _proxiedConnections),
        (int)Interlocked.Read(ref _failedConnections),
        _clients.Count);

    public SmartProxyServer(int port, int upstreamPort, RouteDatabase? routes = null, AppLog? logSink = null,
        ProfileRoutingMode mode = ProfileRoutingMode.Rule, RoutingRuleSet? customRules = null)
    {
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (upstreamPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(upstreamPort));
        _requestedPort = port;
        _upstreamPort = upstreamPort;
        _routes = routes ?? RouteDatabase.Default;
        _logSink = logSink;
        _mode = mode;
        _customRules = customRules ?? RoutingRuleSet.Empty;
    }

    private RouteAction ResolveRoute(string host)
    {
        RouteAction action;
        string key;
        if (_mode == ProfileRoutingMode.Direct)
        {
            action = RouteAction.Direct;
            key = "mode:direct";
        }
        else if (_mode == ProfileRoutingMode.Global)
        {
            action = RouteAction.Proxy;
            key = "mode:global";
        }
        else if (_customRules.TryMatch(host, out action, out var customId))
        {
            key = "custom:" + customId;
        }
        else
        {
            action = _routes.Classify(host);
            key = action == RouteAction.Direct ? "builtin:direct" : "builtin:proxy";
        }
        _ruleHits.AddOrUpdate(key, 1, (_, count) => count + 1);
        return action;
    }

    public Task StartAsync()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopped) != 0, this);
        if (_listener is not null) throw new InvalidOperationException("智能分流服务已经启动。");
        var listener = new TcpListener(IPAddress.Loopback, _requestedPort);
        try
        {
            listener.Start(512);
        }
        catch (SocketException ex)
        {
            listener.Stop();
            throw new InvalidOperationException($"无法在本地端口 {_requestedPort} 启动智能分流：{ex.Message}", ex);
        }
        _listener = listener;
        ListenPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync(listener, _stop.Token);
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (SocketException)
            {
                if (!cancellationToken.IsCancellationRequested) await Task.Delay(25, cancellationToken).ConfigureAwait(false);
                continue;
            }
            client.NoDelay = true;
            var id = Interlocked.Increment(ref _nextSession);
            _clients[id] = client;
            var task = RunSessionAsync(id, client, cancellationToken);
            _sessions[id] = task;
        }
    }

    private async Task RunSessionAsync(long id, TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            await HandleSessionAsync(client, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (Exception)
        {
            // A malformed client must not stop the listener or surface a crash.
            Interlocked.Increment(ref _failedConnections);
        }
        finally
        {
            _clients.TryRemove(id, out _);
            client.Dispose();
            _sessions.TryRemove(id, out _);
        }
    }

    private async Task HandleSessionAsync(TcpClient client, CancellationToken cancellationToken)
    {
        var stream = client.GetStream();
        var first = new byte[1];
        if (await stream.ReadAsync(first.AsMemory(), cancellationToken).ConfigureAwait(false) != 1) return;
        if (first[0] == 0x05)
            await HandleSocks5Async(client, stream, cancellationToken).ConfigureAwait(false);
        else
            await HandleHttpAsync(client, stream, first[0], cancellationToken).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- SOCKS5

    private async Task HandleSocks5Async(TcpClient client, NetworkStream stream, CancellationToken cancellationToken)
    {
        // The first byte (VER = 5) was already consumed by HandleSessionAsync.
        var methodCount = new byte[1];
        await ReadExactlyAsync(stream, methodCount, cancellationToken).ConfigureAwait(false);
        if (methodCount[0] == 0)
        {
            await stream.WriteAsync(new byte[] { 5, 0xFF }, cancellationToken).ConfigureAwait(false);
            return;
        }
        var methods = new byte[methodCount[0]];
        await ReadExactlyAsync(stream, methods, cancellationToken).ConfigureAwait(false);
        if (!methods.Contains((byte)0))
        {
            await stream.WriteAsync(new byte[] { 5, 0xFF }, cancellationToken).ConfigureAwait(false);
            return;
        }
        await stream.WriteAsync(new byte[] { 5, 0 }, cancellationToken).ConfigureAwait(false);

        var request = new byte[4];
        await ReadExactlyAsync(stream, request, cancellationToken).ConfigureAwait(false);
        if (request[0] != 5 || request[2] != 0)
        {
            await WriteSocksReplyAsync(stream, 1, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (request[1] != 1)
        {
            // TCP CONNECT is supported; UDP ASSOCIATE and BIND are not.
            await WriteSocksReplyAsync(stream, 7, cancellationToken).ConfigureAwait(false);
            return;
        }
        string host;
        switch (request[3])
        {
            case 1:
                var v4 = new byte[4];
                await ReadExactlyAsync(stream, v4, cancellationToken).ConfigureAwait(false);
                host = new IPAddress(v4).ToString();
                break;
            case 4:
                var v6 = new byte[16];
                await ReadExactlyAsync(stream, v6, cancellationToken).ConfigureAwait(false);
                host = new IPAddress(v6).ToString();
                break;
            case 3:
                var length = new byte[1];
                await ReadExactlyAsync(stream, length, cancellationToken).ConfigureAwait(false);
                if (length[0] == 0)
                {
                    await WriteSocksReplyAsync(stream, 1, cancellationToken).ConfigureAwait(false);
                    return;
                }
                var name = new byte[length[0]];
                await ReadExactlyAsync(stream, name, cancellationToken).ConfigureAwait(false);
                host = Encoding.ASCII.GetString(name);
                break;
            default:
                await WriteSocksReplyAsync(stream, 8, cancellationToken).ConfigureAwait(false);
                return;
        }
        var portBytes = new byte[2];
        await ReadExactlyAsync(stream, portBytes, cancellationToken).ConfigureAwait(false);
        var port = BinaryPrimitives.ReadUInt16BigEndian(portBytes);
        if (port == 0) { await WriteSocksReplyAsync(stream, 1, cancellationToken).ConfigureAwait(false); return; }

        TcpClient? target = null;
        try
        {
            target = await ConnectAsync(host, port, ResolveRoute(host), cancellationToken).ConfigureAwait(false);
            await WriteSocksReplyAsync(stream, 0, cancellationToken).ConfigureAwait(false);
            await RelayAsync(client, stream, target, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is SocketException or IOException or TimeoutException)
        {
            Interlocked.Increment(ref _failedConnections);
            try { await WriteSocksReplyAsync(stream, 5, cancellationToken).ConfigureAwait(false); } catch { }
        }
        finally { target?.Dispose(); }
    }

    private static async Task WriteSocksReplyAsync(Stream stream, byte status, CancellationToken cancellationToken)
    {
        var reply = new byte[] { 5, status, 0, 1, 0, 0, 0, 0, 0, 0 };
        await stream.WriteAsync(reply, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ HTTP

    private async Task HandleHttpAsync(TcpClient client, NetworkStream stream, byte first, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxHttpHeaderBytes];
        buffer[0] = first;
        int count = 1, terminator = -1;
        while (terminator < 0 && count < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(count, buffer.Length - count), cancellationToken).ConfigureAwait(false);
            if (read == 0) return;
            var oldCount = count;
            count += read;
            terminator = FindHeaderTerminator(buffer, oldCount, count);
        }
        if (terminator < 0)
        {
            await WriteHttpFailureAsync(stream, 431, "Request Header Fields Too Large", cancellationToken).ConfigureAwait(false);
            return;
        }
        var payloadStart = terminator + 4;
        var leftover = buffer.AsSpan(payloadStart, count - payloadStart).ToArray();
        var header = Encoding.Latin1.GetString(buffer, 0, terminator);
        var lines = header.Split("\r\n");
        if (lines.Length == 0) { await WriteHttpFailureAsync(stream, 400, "Bad Request", cancellationToken).ConfigureAwait(false); return; }
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length != 3 || requestLine[0].Length == 0 ||
            !requestLine[0].All(c => c is >= 'A' and <= 'Z') || !requestLine[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
        {
            await WriteHttpFailureAsync(stream, 400, "Bad Request", cancellationToken).ConfigureAwait(false);
            return;
        }
        var method = requestLine[0];
        var targetText = requestLine[1];
        var version = requestLine[2];
        TcpClient? target = null;
        try
        {
            if (method == "CONNECT")
            {
                if (!TryParseAuthority(targetText, -1, out var host, out var port))
                {
                    await WriteHttpFailureAsync(stream, 400, "Bad Request", cancellationToken).ConfigureAwait(false);
                    return;
                }
                target = await ConnectAsync(host, port, ResolveRoute(host), cancellationToken).ConfigureAwait(false);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 Connection Established\r\nProxy-Agent: Tsubasa Desk\r\n\r\n"), cancellationToken).ConfigureAwait(false);
                await RelayAsync(client, stream, target, cancellationToken).ConfigureAwait(false);
                return;
            }

            string connectHost;
            int connectPort;
            string path;
            if (targetText.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(targetText, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
            {
                connectHost = uri.IdnHost;
                connectPort = uri.IsDefaultPort ? 80 : uri.Port;
                path = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;
            }
            else if (targetText.StartsWith('/'))
            {
                var hostHeader = lines.Skip(1).FirstOrDefault(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))?.Trim();
                if (hostHeader is null || !TryParseAuthority(hostHeader[5..].Trim().TrimStart(':').Trim(), 80, out connectHost, out connectPort))
                {
                    await WriteHttpFailureAsync(stream, 400, "Bad Request", cancellationToken).ConfigureAwait(false);
                    return;
                }
                path = targetText;
            }
            else
            {
                await WriteHttpFailureAsync(stream, 400, "Bad Request", cancellationToken).ConfigureAwait(false);
                return;
            }
            if (string.IsNullOrWhiteSpace(connectHost) || connectHost.Contains('\r') || connectHost.Contains('\n'))
            {
                await WriteHttpFailureAsync(stream, 400, "Bad Request", cancellationToken).ConfigureAwait(false);
                return;
            }

            var forwarded = new StringBuilder();
            forwarded.Append(method).Append(' ').Append(path).Append(' ').Append(version).Append("\r\n");
            foreach (var line in lines.Skip(1))
            {
                if (line.Length == 0) continue;
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var name = line[..colon].Trim();
                if (name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)) continue;
                forwarded.Append(line).Append("\r\n");
            }
            forwarded.Append("Connection: close\r\n\r\n");
            target = await ConnectAsync(connectHost, connectPort, ResolveRoute(connectHost), cancellationToken).ConfigureAwait(false);
            var targetStream = target.GetStream();
            var head = Encoding.Latin1.GetBytes(forwarded.ToString());
            if (head.Length > 0) await targetStream.WriteAsync(head, cancellationToken).ConfigureAwait(false);
            if (leftover.Length > 0) await targetStream.WriteAsync(leftover, cancellationToken).ConfigureAwait(false);
            await RelayAsync(client, stream, target, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is SocketException or IOException or TimeoutException)
        {
            Interlocked.Increment(ref _failedConnections);
            try
            {
                if (stream.Socket is not null)
                    await WriteHttpFailureAsync(stream, 502, "Bad Gateway", CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        }
        finally { target?.Dispose(); }
    }

    private static int FindHeaderTerminator(byte[] buffer, int oldCount, int count)
    {
        for (var i = Math.Max(0, oldCount - 3); i + 3 < count; i++)
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n') return i;
        return -1;
    }

    private static async Task WriteHttpFailureAsync(Stream stream, int status, string reason, CancellationToken cancellationToken)
    {
        var body = $"Tsubasa Desk: {reason}\r\n";
        var header = $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(body), cancellationToken).ConfigureAwait(false);
    }

    private static bool TryParseAuthority(string text, int defaultPort, out string host, out int port)
    {
        host = "";
        port = defaultPort;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var value = text.Trim();
        string portText;
        if (value.StartsWith('['))
        {
            var close = value.IndexOf(']');
            if (close <= 1) return false;
            host = value[1..close];
            var rest = value[(close + 1)..];
            if (rest.Length == 0) { portText = ""; }
            else if (rest.StartsWith(':')) { portText = rest[1..]; }
            else return false;
        }
        else
        {
            var colon = value.LastIndexOf(':');
            if (colon >= 0)
            {
                if (value.IndexOf(':') != colon) return false;
                host = value[..colon];
                portText = value[(colon + 1)..];
            }
            else { host = value; portText = ""; }
        }
        if (host.Length == 0 || host.Any(char.IsControl) || host.Any(char.IsWhiteSpace)) return false;
        if (portText.Length == 0)
        {
            if (defaultPort < 0) return false;
            return true;
        }
        return int.TryParse(portText, System.Globalization.NumberStyles.None, null, out port) && port is >= 1 and <= 65535;
    }

    // -------------------------------------------------------------- transport

    private async Task<TcpClient> ConnectAsync(string host, int port, RouteAction action, CancellationToken cancellationToken)
    {
        if (port is < 1 or > 65535) throw new IOException("目标端口无效。");
        if (action == RouteAction.Direct)
        {
            var direct = new TcpClient { NoDelay = true };
            try
            {
                await direct.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref _directConnections);
                return direct;
            }
            catch
            {
                direct.Dispose();
                throw;
            }
        }

        var tunnelled = new TcpClient { NoDelay = true };
        try
        {
            await tunnelled.ConnectAsync(IPAddress.Loopback, _upstreamPort, cancellationToken).ConfigureAwait(false);
            await NegotiateUpstreamSocks5Async(tunnelled.GetStream(), host, port, cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _proxiedConnections);
            return tunnelled;
        }
        catch
        {
            tunnelled.Dispose();
            throw;
        }
    }

    private static async Task NegotiateUpstreamSocks5Async(NetworkStream stream, string host, int port, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(new byte[] { 5, 1, 0 }, cancellationToken).ConfigureAwait(false);
        var greeting = new byte[2];
        await ReadExactlyAsync(stream, greeting, cancellationToken).ConfigureAwait(false);
        if (greeting[0] != 5 || greeting[1] != 0) throw new IOException("本地隧道核心未接受 SOCKS5 协商。");

        var request = new List<byte> { 5, 1, 0 };
        if (IPAddress.TryParse(host, out var address))
        {
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                request.Add(1);
                request.AddRange(address.GetAddressBytes());
            }
            else
            {
                request.Add(4);
                request.AddRange(address.GetAddressBytes());
            }
        }
        else
        {
            var name = Encoding.ASCII.GetBytes(host);
            if (name.Length is 0 or > 255) throw new IOException("目标域名无效。");
            request.Add(3);
            request.Add((byte)name.Length);
            request.AddRange(name);
        }
        request.Add((byte)(port >> 8));
        request.Add((byte)(port & 0xff));
        await stream.WriteAsync(request.ToArray(), cancellationToken).ConfigureAwait(false);

        var replyHead = new byte[4];
        await ReadExactlyAsync(stream, replyHead, cancellationToken).ConfigureAwait(false);
        if (replyHead[0] != 5 || replyHead[1] != 0) throw new IOException($"隧道核心未能连接目标（SOCKS5 状态 {replyHead[1]}）。");
        int addressLength = replyHead[3] switch { 1 => 4, 4 => 16, 3 => await ReadByteAsync(stream, cancellationToken).ConfigureAwait(false), _ => throw new IOException("隧道核心返回了无效的 SOCKS5 应答。") };
        var discard = new byte[addressLength + 2];
        await ReadExactlyAsync(stream, discard, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte> ReadByteAsync(Stream stream, CancellationToken cancellationToken)
    {
        var one = new byte[1];
        await ReadExactlyAsync(stream, one, cancellationToken).ConfigureAwait(false);
        return one[0];
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer[read..], cancellationToken).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException("本地代理连接提前结束。");
            read += count;
        }
    }

    private static async Task RelayAsync(TcpClient client, NetworkStream clientStream, TcpClient target, CancellationToken cancellationToken)
    {
        var targetStream = target.GetStream();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var upward = CopyAndHalfCloseAsync(clientStream, targetStream, target.Client, linked.Token);
        var downward = CopyAndHalfCloseAsync(targetStream, clientStream, client.Client, linked.Token);
        var first = await Task.WhenAny(upward, downward).ConfigureAwait(false);
        if (ReferenceEquals(first, downward))
        {
            try { await downward.ConfigureAwait(false); } catch { }
            linked.Cancel();
            try { await upward.ConfigureAwait(false); } catch { }
        }
        else
        {
            var clean = true;
            try { await upward.ConfigureAwait(false); } catch { clean = false; }
            if (clean)
            {
                try { await downward.ConfigureAwait(false); } catch { }
            }
            else
            {
                linked.Cancel();
                try { await downward.ConfigureAwait(false); } catch { }
            }
        }
    }

    private static async Task CopyAndHalfCloseAsync(NetworkStream source, NetworkStream destination, Socket destinationSocket, CancellationToken cancellationToken)
    {
        await source.CopyToAsync(destination, 65536, cancellationToken).ConfigureAwait(false);
        try { destinationSocket.Shutdown(SocketShutdown.Send); } catch (SocketException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        _stop.Cancel();
        try { _listener?.Stop(); } catch { }
        foreach (var pair in _clients) try { pair.Value.Dispose(); } catch { }
        if (_acceptLoop is not null) try { await _acceptLoop.ConfigureAwait(false); } catch { }
        var sessions = _sessions.Values.ToArray();
        if (sessions.Length > 0) try { await Task.WhenAll(sessions).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        _stop.Dispose();
        if (_logSink is not null)
        {
            var stats = Stats;
            _logSink.Info($"智能分流代理已停止：直连 {stats.DirectConnections} 次，隧道代理 {stats.ProxiedConnections} 次，失败 {stats.FailedConnections} 次。");
        }
    }
}
