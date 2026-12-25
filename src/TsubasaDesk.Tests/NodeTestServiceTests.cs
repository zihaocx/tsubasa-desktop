using System.Net;
using System.Net.Sockets;
using System.Text;
using TsubasaDesk.Core.Diagnostics;
using TsubasaDesk.Core.Networking;

namespace TsubasaDesk.Tests;

public sealed class NodeTestServiceTests
{
    [Fact]
    public async Task Egress_probe_reads_public_ip_through_local_proxy_and_falls_back_after_error()
    {
        var (ip, requests) = await RunProxyAsync(
            [("503", ""), ("200", "2001:db8::55\n")],
            ["http://first.probe.test/ip", "http://second.probe.test/ip"]);

        Assert.Equal("2001:db8::55", ip);
        Assert.Equal(2, requests.Count);
        Assert.StartsWith("GET http://first.probe.test/ip HTTP/1.1", requests[0]);
        Assert.StartsWith("GET http://second.probe.test/ip HTTP/1.1", requests[1]);
    }

    [Fact]
    public async Task Egress_probe_ignores_non_ip_responses_and_invalid_proxy_addresses()
    {
        var (ip, _) = await RunProxyAsync([("200", "<html>not an ip</html>")], ["http://probe.test/ip"]);
        Assert.Null(ip);
        var probe = new EgressIpProbe([new Uri("http://probe.test/ip")]);
        Assert.Null(await probe.QueryAsync(""));
        Assert.Null(await probe.QueryAsync("not a proxy"));
        Assert.Throws<ArgumentException>(() => new EgressIpProbe([]));
    }

    [Fact]
    public async Task Node_test_service_reports_missing_core_and_timeout_without_leaving_runtime_files()
    {
        using var dir = new TemporaryDirectory("node-test");
        var missing = new NodeTestService(dir.Path, Path.Combine(dir.Path, "missing-yamabiko.exe"));
        var missingResult = await missing.TestOneAsync(TestProfiles.Valid());
        Assert.False(missingResult.Success);
        Assert.Contains("yamabiko.exe", missingResult.Message);

        var engine = Path.Combine(AppContext.BaseDirectory, "engine", "yamabiko.exe");
        Assert.True(File.Exists(engine));
        var dataDir = Path.Combine(dir.Path, "data");
        var service = new NodeTestService(dataDir, engine, TimeSpan.FromMilliseconds(1200));
        var profile = TestProfiles.Valid(secret: "unit-test-only");
        profile.Servers = ["127.0.0.1:9"];
        profile.Calibrate = false;
        profile.BypassMainland = false;

        var result = await service.TestOneAsync(profile);

        Assert.False(result.Success);
        Assert.Contains("超时", result.Message);
        Assert.True(result.Elapsed > TimeSpan.FromSeconds(1));
        if (Directory.Exists(dataDir))
            Assert.Empty(Directory.GetFiles(dataDir, "*", SearchOption.AllDirectories));
    }

    private static async Task<(string? Ip, List<string> Requests)> RunProxyAsync(
        (string Status, string Body)[] responses, string[] endpoints)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var requests = new List<string>();
        var server = Task.Run(async () =>
        {
            foreach (var (status, body) in responses)
            {
                using var client = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync() ?? "";
                string? header;
                do { header = await reader.ReadLineAsync(); } while (!string.IsNullOrEmpty(header));
                requests.Add(requestLine);
                var bytes = Encoding.UTF8.GetBytes(body);
                var head = $"HTTP/1.1 {status} Probe\r\nContent-Type: text/plain\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                await stream.WriteAsync(bytes);
                await stream.FlushAsync();
            }
        });
        try
        {
            var probe = new EgressIpProbe(endpoints.Select(e => new Uri(e)), TimeSpan.FromSeconds(3));
            var ip = await probe.QueryAsync($"127.0.0.1:{port}");
            await server.WaitAsync(TimeSpan.FromSeconds(5));
            return (ip, requests);
        }
        finally { listener.Stop(); }
    }
}
