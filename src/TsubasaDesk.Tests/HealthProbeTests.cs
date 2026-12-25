using System.Net;
using System.Net.Sockets;
using System.Text;
using TsubasaDesk.Core.Networking;

namespace TsubasaDesk.Tests;

public sealed class HealthProbeTests
{
    [Fact]
    public void Auto_reconnect_policy_uses_bounded_retry_delays_and_attempt_budget()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), AutoReconnectPolicy.DelayBeforeNextAttempt(0));
        Assert.Equal(TimeSpan.FromSeconds(5), AutoReconnectPolicy.DelayBeforeNextAttempt(1));
        Assert.Equal(TimeSpan.FromSeconds(10), AutoReconnectPolicy.DelayBeforeNextAttempt(2));
        Assert.Equal(TimeSpan.FromSeconds(10), AutoReconnectPolicy.DelayBeforeNextAttempt(99));
        Assert.True(AutoReconnectPolicy.CanRetry(0));
        Assert.True(AutoReconnectPolicy.CanRetry(AutoReconnectPolicy.MaxAttempts - 1));
        Assert.False(AutoReconnectPolicy.CanRetry(AutoReconnectPolicy.MaxAttempts));
        Assert.False(AutoReconnectPolicy.CanRetry(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => AutoReconnectPolicy.DelayBeforeNextAttempt(-1));
    }

    [Fact]
    public void Health_failure_tracker_requires_consecutive_failures_and_success_resets_the_streak()
    {
        var tracker = new HealthFailureTracker(3);

        Assert.False(tracker.RecordFailure());
        Assert.Equal(1, tracker.ConsecutiveFailures);
        Assert.False(tracker.RecordFailure());
        Assert.Equal(2, tracker.ConsecutiveFailures);
        tracker.RecordSuccess();
        Assert.Equal(0, tracker.ConsecutiveFailures);
        Assert.False(tracker.RecordFailure());
        Assert.False(tracker.RecordFailure());
        Assert.True(tracker.RecordFailure());
        Assert.Equal(0, tracker.ConsecutiveFailures);
        Assert.True(new HealthFailureTracker(1).RecordFailure());
        Assert.Throws<ArgumentOutOfRangeException>(() => new HealthFailureTracker(0));
    }

    [Fact]
    public async Task Health_probe_returns_true_when_local_proxy_returns_204()
    {
        var (result, requests) = await RunProxyProbeAsync(["204"], ["http://probe.test/generate_204"]);

        Assert.True(result);
        Assert.StartsWith("GET http://probe.test/generate_204 HTTP/1.1", requests[0]);
    }

    [Fact]
    public async Task Health_probe_falls_through_to_the_next_endpoint_after_a_failed_response()
    {
        var (result, requests) = await RunProxyProbeAsync(
            ["503", "204"],
            ["http://first.probe.test/generate_204", "http://second.probe.test/generate_204"]);

        Assert.True(result);
        Assert.Equal(2, requests.Count);
        Assert.Contains("first.probe.test", requests[0]);
        Assert.Contains("second.probe.test", requests[1]);
    }

    [Fact]
    public async Task Health_probe_returns_false_when_every_endpoint_fails()
    {
        var (result, requests) = await RunProxyProbeAsync(
            ["503", "502"],
            ["http://first.probe.test/generate_204", "http://second.probe.test/generate_204"]);

        Assert.False(result);
        Assert.Equal(2, requests.Count);
    }

    [Fact]
    public async Task Health_probe_rejects_invalid_proxy_addresses_and_configuration()
    {
        var probe = new TunnelHealthProbe([new Uri("http://probe.test/generate_204")]);

        Assert.False(await probe.CheckAsync(""));
        Assert.False(await probe.CheckAsync("not a proxy"));
        Assert.Throws<ArgumentException>(() => new TunnelHealthProbe([]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TunnelHealthProbe(null, TimeSpan.Zero));
    }

    private static async Task<(bool Result, List<string> Requests)> RunProxyProbeAsync(string[] statusCodes, string[] endpoints)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var requests = new List<string>();
        var server = Task.Run(async () =>
        {
            for (var i = 0; i < statusCodes.Length; i++)
            {
                using var client = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync() ?? "";
                string? header;
                do { header = await reader.ReadLineAsync(); } while (!string.IsNullOrEmpty(header));
                requests.Add(requestLine);
                var response = $"HTTP/1.1 {statusCodes[i]} Probe\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
                await stream.FlushAsync();
            }
        });
        try
        {
            var probe = new TunnelHealthProbe(endpoints.Select(e => new Uri(e)), TimeSpan.FromSeconds(3));
            var result = await probe.CheckAsync($"127.0.0.1:{port}");
            await server.WaitAsync(TimeSpan.FromSeconds(5));
            return (result, requests);
        }
        finally
        {
            listener.Stop();
        }
    }
}
