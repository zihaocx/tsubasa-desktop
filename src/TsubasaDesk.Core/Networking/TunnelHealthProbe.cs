using System.Net;
using System.Net.Sockets;

namespace TsubasaDesk.Core.Networking;

/// <summary>
/// Sends tiny HTTPS requests through the client's own local HTTP proxy.
/// Success proves the path from the local listener through the tunnel to the internet is usable;
/// this is stronger than checking that the local socket is merely open.
/// </summary>
public sealed class TunnelHealthProbe
{
    private static readonly Uri[] DefaultEndpoints =
    [
        new("https://www.gstatic.com/generate_204"),
        new("https://cp.cloudflare.com/generate_204")
    ];

    private readonly IReadOnlyList<Uri> _endpoints;
    private readonly TimeSpan _perEndpointTimeout;

    public TunnelHealthProbe(IEnumerable<Uri>? endpoints = null, TimeSpan? perEndpointTimeout = null)
    {
        _endpoints = (endpoints ?? DefaultEndpoints).ToArray();
        if (_endpoints.Count == 0) throw new ArgumentException("At least one probe endpoint is required.", nameof(endpoints));
        if (_endpoints.Any(e => !e.IsAbsoluteUri)) throw new ArgumentException("Probe endpoints must be absolute URIs.", nameof(endpoints));
        _perEndpointTimeout = perEndpointTimeout ?? TimeSpan.FromSeconds(4);
        if (_perEndpointTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(perEndpointTimeout));
    }

    public async Task<bool> CheckAsync(string proxyAddress, CancellationToken cancellationToken = default)
    {
        if (!TryParseProxy(proxyAddress, out var proxyUri)) return false;

        using var handler = new HttpClientHandler
        {
            Proxy = new WebProxy(proxyUri) { BypassProxyOnLocal = false },
            UseProxy = true,
            AllowAutoRedirect = false,
            UseCookies = false
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TsubasaDesk-Health/1.0");

        foreach (var endpoint in _endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_perEndpointTimeout);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.IsSuccessStatusCode) return true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // This endpoint timed out; try the next one within the overall health check.
            }
            catch (HttpRequestException) { }
            catch (IOException) { }
            catch (SocketException) { }
        }
        return false;
    }

    private static bool TryParseProxy(string proxyAddress, out Uri proxyUri)
    {
        proxyUri = null!;
        if (string.IsNullOrWhiteSpace(proxyAddress)) return false;
        var text = proxyAddress.Trim();
        if (!text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var parsed)) return false;
        proxyUri = parsed;
        return (proxyUri.Scheme == Uri.UriSchemeHttp || proxyUri.Scheme == Uri.UriSchemeHttps) &&
               !string.IsNullOrEmpty(proxyUri.Host) && proxyUri.Port > 0;
    }
}
