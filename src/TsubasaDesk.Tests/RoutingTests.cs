using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TsubasaDesk.Core.Routing;

namespace TsubasaDesk.Tests;

public sealed partial class RoutingTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);

    // ------------------------------------------------------------ rules engine

    [Theory]
    [InlineData("baidu.com")]
    [InlineData("www.baidu.com")]
    [InlineData("weibo.com")]
    [InlineData("qq.com")]
    [InlineData("alidns.com")]
    [InlineData("doh.pub")]
    [InlineData("dot.pub")]
    [InlineData("360.cn")]
    [InlineData("onedns.net")]
    [InlineData("localhost")]
    [InlineData("router.lan")]
    [InlineData("127.0.0.1")]
    [InlineData("10.20.30.40")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.1.8")]
    [InlineData("100.64.0.1")]
    [InlineData("169.254.1.2")]
    [InlineData("223.5.5.5")]
    [InlineData("223.6.6.6")]
    [InlineData("119.29.29.29")]
    [InlineData("114.114.114.114")]
    [InlineData("1.2.4.8")]
    [InlineData("::1")]
    [InlineData("fd12:3456::1")]
    [InlineData("2400:3200::1")]
    public void Mainland_private_and_chinese_dns_destinations_are_direct(string host) =>
        Assert.Equal(RouteAction.Direct, RouteDatabase.Default.Classify(host));

    [Theory]
    [InlineData("google.com")]
    [InlineData("www.google.com")]
    [InlineData("mail.google.com")]
    [InlineData("google.com.hk")]
    [InlineData("google.cn")]
    [InlineData("youtube.com")]
    [InlineData("github.com")]
    [InlineData("raw.githubusercontent.com")]
    [InlineData("api.openai.com")]
    [InlineData("x.com")]
    [InlineData("example.com")]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("2606:4700:4700::1111")]
    public void Google_foreign_and_unknown_destinations_default_to_proxy(string host) =>
        Assert.Equal(RouteAction.Proxy, RouteDatabase.Default.Classify(host));

    [Fact]
    public void Classification_is_case_and_trailing_dot_insensitive_and_google_wins_over_other_rules()
    {
        var routes = RouteDatabase.Default;

        Assert.Equal(RouteAction.Direct, routes.Classify("  WWW.Baidu.COM. "));
        Assert.Equal(RouteAction.Proxy, routes.Classify("WWW.GOOGLE.COM."));
        // Direct DNS hosts are direct, but global DNS servers (not on that list) stay proxied.
        Assert.Equal(RouteAction.Direct, routes.Classify("dns.alidns.com"));
        Assert.Equal(RouteAction.Proxy, routes.Classify("dns.google"));
        Assert.Equal(RouteAction.Proxy, routes.Classify("dns.google."));
    }

    [Fact]
    public void Embedded_rules_report_all_three_lists_and_invalid_hosts_fail_closed()
    {
        var routes = RouteDatabase.Default;
        // Dataset from v2rayN's classic routing lists: 1,090 proxy rules,
        // 108,708 direct rules and the v4/v6 direct ranges. Range tables are
        // normalized while loading, so compare conservative lower bounds.
        Assert.True(routes.ProxyDomainRuleCount >= 1_000);
        Assert.True(routes.DirectDomainRuleCount >= 100_000);
        Assert.True(routes.Ipv4DirectRangeCount >= 2_800);
        Assert.True(routes.Ipv6DirectRangeCount >= 850);
        Assert.Equal(RouteAction.Proxy, routes.Classify(""));
        Assert.Equal(RouteAction.Proxy, routes.Classify(new string('a', 64) + ".com"));
        Assert.Equal(RouteAction.Proxy, routes.Classify("bad host"));
        Assert.Equal(RouteAction.Proxy, routes.Classify("256.256.256.256"));
    }

    [Fact]
    public void Bypass_mainland_is_enabled_by_default_cloned_and_roundtrips_through_vault()
    {
        var profile = TestProfiles.Valid();
        Assert.True(profile.BypassMainland);
        profile.BypassMainland = false;
        Assert.False(profile.Clone().BypassMainland);

        using var dir = new TemporaryDirectory("routing-vault");
        var repository = new TsubasaDesk.Core.Storage.ProfileRepository(
            new TsubasaDesk.Core.Storage.ProfileStore(dir.Path, new TsubasaDesk.Core.Security.DpapiProtector()));
        var saved = repository.Upsert(profile);
        Assert.False(saved.BypassMainland);
        var reloaded = new TsubasaDesk.Core.Storage.ProfileRepository(
            new TsubasaDesk.Core.Storage.ProfileStore(dir.Path, new TsubasaDesk.Core.Security.DpapiProtector())).State.Profiles.Single();
        Assert.False(reloaded.BypassMainland);
    }

    // --------------------------------------------------------- smart front end

    [Fact]
    public async Task Socks5_direct_route_echoes_to_a_mainland_or_private_destination_without_upstream()
    {
        await using var destination = new EchoServer();
        // Nothing listens on port 9; a direct connection must never try the upstream.
        await using var router = new SmartProxyServer(0, 9);
        await router.StartAsync();
        using var client = await ConnectAsync(router.ListenPort);
        var stream = client.GetStream();

        await stream.WriteAsync(new byte[] { 5, 1, 0 });
        Assert.Equal(new byte[] { 5, 0 }, await ReadBytesAsync(stream, 2));
        await stream.WriteAsync(SocksRequest(IPAddress.Loopback, destination.Port));
        var reply = await ReadBytesAsync(stream, 10);
        Assert.Equal(0, reply[1]);
        await AssertEchoAsync(stream, "direct socks payload");

        var stats = router.Stats;
        Assert.Equal(1, stats.DirectConnections);
        Assert.Equal(0, stats.ProxiedConnections);
        Assert.Equal(0, stats.FailedConnections);
    }

    [Fact]
    public async Task Socks5_proxy_route_preserves_domain_and_passes_only_the_domain_to_upstream()
    {
        await using var upstream = new FakeSocks5EchoServer();
        await using var router = new SmartProxyServer(0, upstream.Port);
        await router.StartAsync();
        using var client = await ConnectAsync(router.ListenPort);
        var stream = client.GetStream();

        await stream.WriteAsync(new byte[] { 5, 1, 0 });
        Assert.Equal(new byte[] { 5, 0 }, await ReadBytesAsync(stream, 2));
        await stream.WriteAsync(SocksDomainRequest("www.google.com", 443));
        var reply = await ReadBytesAsync(stream, 10);
        Assert.Equal(0, reply[1]);
        await AssertEchoAsync(stream, "via upstream socks");

        var request = await upstream.NextRequest.Task.WaitAsync(Timeout);
        Assert.Equal((3, "www.google.com", 443), request);
        Assert.Equal(1, router.Stats.ProxiedConnections);
        Assert.Equal(0, router.Stats.DirectConnections);
    }

    [Fact]
    public async Task Http_connect_direct_tunnel_is_not_intercepted_and_echoes_bytes()
    {
        await using var destination = new EchoServer();
        await using var router = new SmartProxyServer(0, 9);
        await router.StartAsync();
        using var client = await ConnectAsync(router.ListenPort);
        var stream = client.GetStream();

        var connect = $"CONNECT 127.0.0.1:{destination.Port} HTTP/1.1\r\nHost: 127.0.0.1:{destination.Port}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(connect));
        var response = await ReadHttpHeadAsync(stream);
        Assert.StartsWith("HTTP/1.1 200", response);
        // Deliberately opaque bytes, not valid TLS: the tunnel must carry them untouched.
        await AssertEchoAsync(stream, "\u0000\u0001opaque-bytes\u00ff");
        Assert.Equal(1, router.Stats.DirectConnections);
    }

    [Fact]
    public async Task Http_connect_proxy_route_forwards_hostname_to_socks_upstream()
    {
        await using var upstream = new FakeSocks5EchoServer();
        await using var router = new SmartProxyServer(0, upstream.Port);
        await router.StartAsync();
        using var client = await ConnectAsync(router.ListenPort);
        var stream = client.GetStream();

        await stream.WriteAsync(Encoding.ASCII.GetBytes("CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 200", await ReadHttpHeadAsync(stream));
        await AssertEchoAsync(stream, "opaque tunneled payload");

        Assert.Equal((3, "example.com", 443), await upstream.NextRequest.Task.WaitAsync(Timeout));
        Assert.Equal(1, router.Stats.ProxiedConnections);
    }

    [Fact]
    public async Task Plain_http_direct_route_is_rewritten_to_origin_form_and_strips_proxy_headers()
    {
        await using var origin = new CapturingHttpServer("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
        await using var router = new SmartProxyServer(0, 9);
        await router.StartAsync();
        using var client = await ConnectAsync(router.ListenPort);
        var stream = client.GetStream();

        var request = $"GET http://127.0.0.1:{origin.Port}/hello?x=1 HTTP/1.1\r\n" +
                      $"Host: 127.0.0.1:{origin.Port}\r\nProxy-Authorization: Basic c2VjcmV0\r\n" +
                      "Proxy-Connection: keep-alive\r\nConnection: keep-alive\r\nUser-Agent: routing-test\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        var response = await ReadToEndAsync(stream);

        Assert.StartsWith("HTTP/1.1 200 OK", response);
        Assert.EndsWith("\r\n\r\nok", response);
        var seen = await origin.NextRequest.Task.WaitAsync(Timeout);
        Assert.StartsWith("GET /hello?x=1 HTTP/1.1\r\n", seen);
        Assert.Contains("User-Agent: routing-test\r\n", seen);
        Assert.Contains("Connection: close\r\n", seen);
        Assert.DoesNotContain("Proxy-Authorization", seen, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Proxy-Connection", seen, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("c2VjcmV0", seen);
        Assert.Equal(1, router.Stats.DirectConnections);
    }

    [Fact]
    public async Task Plain_http_proxy_route_uses_remote_hostname_and_keeps_post_body_intact()
    {
        await using var upstream = new FakeSocks5EchoServer();
        await using var router = new SmartProxyServer(0, upstream.Port);
        await router.StartAsync();
        using var client = await ConnectAsync(router.ListenPort);
        var stream = client.GetStream();
        const string body = "field=value&second=two";
        var request = $"POST http://example.com/upload?q=1 HTTP/1.1\r\nHost: example.com\r\nContent-Length: {body.Length}\r\nConnection: keep-alive\r\n\r\n{body}";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));

        // Fake upstream echoes the rewritten request. Read exactly the rewritten
        // bytes because a live keep-alive tunnel stays open for the next request.
        var expectedForward = $"POST /upload?q=1 HTTP/1.1\r\nHost: example.com\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
        var echoed = Encoding.UTF8.GetString(await ReadBytesAsync(stream, Encoding.UTF8.GetByteCount(expectedForward)));
        Assert.StartsWith("POST /upload?q=1 HTTP/1.1\r\n", echoed);
        Assert.EndsWith("\r\n\r\n" + body, echoed);
        Assert.DoesNotContain("example.com/upload", echoed);
        Assert.Equal((3, "example.com", 80), await upstream.NextRequest.Task.WaitAsync(Timeout));
        Assert.Equal(1, router.Stats.ProxiedConnections);
    }

    [Fact]
    public async Task Unsupported_socks_commands_and_invalid_http_return_errors_while_listener_stays_healthy()
    {
        await using var destination = new EchoServer();
        await using var router = new SmartProxyServer(0, 9);
        await router.StartAsync();

        using (var bad = await ConnectAsync(router.ListenPort))
        {
            var stream = bad.GetStream();
            await stream.WriteAsync(new byte[] { 5, 1, 0 });
            await ReadBytesAsync(stream, 2);
            // UDP ASSOCIATE is intentionally unsupported.
            await stream.WriteAsync(new byte[] { 5, 3, 0, 1, 127, 0, 0, 1, 0, 53 });
            Assert.Equal(7, (await ReadBytesAsync(stream, 10))[1]);
        }
        using (var bad = await ConnectAsync(router.ListenPort))
        {
            var stream = bad.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes("not a proxy request\r\n\r\n"));
            Assert.StartsWith("HTTP/1.1 400", await ReadHttpHeadAsync(stream));
        }
        // Refused direct destination yields a SOCKS failure not a dead router.
        int unusedPort;
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            unusedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }
        using (var failed = await ConnectAsync(router.ListenPort))
        {
            var stream = failed.GetStream();
            await stream.WriteAsync(new byte[] { 5, 1, 0 });
            await ReadBytesAsync(stream, 2);
            await stream.WriteAsync(SocksRequest(IPAddress.Loopback, unusedPort));
            Assert.NotEqual(0, (await ReadBytesAsync(stream, 10))[1]);
        }
        Assert.True(router.Stats.FailedConnections >= 1);

        using var good = await ConnectAsync(router.ListenPort);
        var goodStream = good.GetStream();
        await goodStream.WriteAsync(new byte[] { 5, 1, 0 });
        Assert.Equal(new byte[] { 5, 0 }, await ReadBytesAsync(goodStream, 2));
        await goodStream.WriteAsync(SocksRequest(IPAddress.Loopback, destination.Port));
        Assert.Equal(0, (await ReadBytesAsync(goodStream, 10))[1]);
        await AssertEchoAsync(goodStream, "still healthy");
    }

    [Fact]
    public async Task Proxy_route_reports_failure_when_upstream_socks_is_unavailable()
    {
        await using var router = new SmartProxyServer(0, 9);
        await router.StartAsync();
        using var client = await ConnectAsync(router.ListenPort);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 0 });
        await ReadBytesAsync(stream, 2);
        await stream.WriteAsync(SocksDomainRequest("example.com", 443));
        Assert.NotEqual(0, (await ReadBytesAsync(stream, 10))[1]);
        Assert.True(router.Stats.FailedConnections >= 1);
        Assert.Equal(0, router.Stats.ProxiedConnections);
    }

    // ---------------------------------------------------------------- helpers

    private static async Task<TcpClient> ConnectAsync(int port)
    {
        var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(Timeout);
        return client;
    }

    private static async Task<byte[]> ReadBytesAsync(Stream stream, int count)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer).AsTask().WaitAsync(Timeout);
        return buffer;
    }

    private static async Task AssertEchoAsync(Stream stream, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await stream.WriteAsync(bytes);
        Assert.Equal(bytes, await ReadBytesAsync(stream, bytes.Length));
    }

    private static async Task<string> ReadHttpHeadAsync(Stream stream)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (bytes.Count < 16_384)
        {
            await stream.ReadExactlyAsync(one).AsTask().WaitAsync(Timeout);
            bytes.Add(one[0]);
            if (bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n')
                return Encoding.ASCII.GetString(bytes.ToArray());
        }
        throw new Xunit.Sdk.XunitException("HTTP response head was not terminated.");
    }

    private static async Task<string> ReadToEndAsync(Stream stream)
    {
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory).WaitAsync(Timeout);
        return Encoding.UTF8.GetString(memory.ToArray());
    }

    private static byte[] SocksRequest(IPAddress address, int port)
    {
        var ip = address.GetAddressBytes();
        var request = new byte[4 + ip.Length + 2];
        request[0] = 5; request[1] = 1; request[2] = 0; request[3] = ip.Length == 4 ? (byte)1 : (byte)4;
        ip.CopyTo(request, 4);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(4 + ip.Length), (ushort)port);
        return request;
    }

    private static byte[] SocksDomainRequest(string host, int port)
    {
        var name = Encoding.ASCII.GetBytes(host);
        var request = new byte[4 + 1 + name.Length + 2];
        request[0] = 5; request[1] = 1; request[2] = 0; request[3] = 3; request[4] = (byte)name.Length;
        name.CopyTo(request, 5);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(5 + name.Length), (ushort)port);
        return request;
    }

    private sealed class EchoServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        public int Port { get; }

        public EchoServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (true)
                {
                    var connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = EchoAsync(connection);
                }
            }
            catch { }
        }

        private async Task EchoAsync(TcpClient connection)
        {
            using (connection)
            {
                try
                {
                    var stream = connection.GetStream();
                    var buffer = new byte[8192];
                    int read;
                    while ((read = await stream.ReadAsync(buffer)) > 0) await stream.WriteAsync(buffer.AsMemory(0, read));
                }
                catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
            await Task.CompletedTask;
        }
    }

    private sealed class FakeSocks5EchoServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        public int Port { get; }
        public TaskCompletionSource<(int Atyp, string Host, int Port)> NextRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeSocks5EchoServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (true)
                {
                    var connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = ServeAsync(connection);
                }
            }
            catch { }
        }

        private async Task ServeAsync(TcpClient connection)
        {
            using (connection)
            {
                try
                {
                    var stream = connection.GetStream();
                    var greeting = new byte[2];
                    await stream.ReadExactlyAsync(greeting);
                    Assert.Equal(5, greeting[0]);
                    var methods = new byte[greeting[1]];
                    await stream.ReadExactlyAsync(methods);
                    if (!methods.Contains((byte)0))
                    {
                        await stream.WriteAsync(new byte[] { 5, 0xff });
                        return;
                    }
                    await stream.WriteAsync(new byte[] { 5, 0 });
                    var head = new byte[4];
                    await stream.ReadExactlyAsync(head);
                    Assert.Equal(5, head[0]);
                    Assert.Equal(1, head[1]);
                    string host;
                    if (head[3] == 1) host = new IPAddress(await ReadBytesAsync(stream, 4)).ToString();
                    else if (head[3] == 3) host = Encoding.ASCII.GetString(await ReadBytesAsync(stream, (await ReadBytesAsync(stream, 1))[0]));
                    else if (head[3] == 4) host = new IPAddress(await ReadBytesAsync(stream, 16)).ToString();
                    else throw new InvalidOperationException("Unexpected ATYP");
                    var portBytes = await ReadBytesAsync(stream, 2);
                    int port = BinaryPrimitives.ReadUInt16BigEndian(portBytes);
                    NextRequest.TrySetResult((head[3], host, port));
                    await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
                    // Echo the application bytes so the test can prove the tunnel is transparent.
                    var buffer = new byte[8192];
                    int read;
                    while ((read = await stream.ReadAsync(buffer)) > 0) await stream.WriteAsync(buffer.AsMemory(0, read));
                }
                catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
            await Task.CompletedTask;
        }
    }

    private sealed class CapturingHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly string _response;
        public int Port { get; }
        public TaskCompletionSource<string> NextRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CapturingHttpServer(string response)
        {
            _response = response;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptOneAsync();
        }

        private async Task AcceptOneAsync()
        {
            try
            {
                using var connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                var stream = connection.GetStream();
                var header = await ReadHttpHeadAsync(stream);
                NextRequest.TrySetResult(header);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(_response));
            }
            catch { }
        }

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
