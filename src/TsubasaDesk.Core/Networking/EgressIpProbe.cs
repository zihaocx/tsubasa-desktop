using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaDesk.Core.Networking;

/// <summary>Asks a public echo service which IP it sees, using the tested local proxy.</summary>
public sealed class EgressIpProbe
{
    private static readonly Uri[] DefaultEndpoints =
    [
        new("https://api.ipify.org/"),
        new("https://ifconfig.me/ip")
    ];

    private readonly IReadOnlyList<Uri> _endpoints;
    private readonly TimeSpan _perEndpointTimeout;

    public EgressIpProbe(IEnumerable<Uri>? endpoints = null, TimeSpan? perEndpointTimeout = null)
    {
        _endpoints = (endpoints ?? DefaultEndpoints).ToArray();
        if (_endpoints.Count == 0) throw new ArgumentException("At least one egress endpoint is required.", nameof(endpoints));
        if (_endpoints.Any(e => !e.IsAbsoluteUri)) throw new ArgumentException("Egress endpoints must be absolute URIs.", nameof(endpoints));
        _perEndpointTimeout = perEndpointTimeout ?? TimeSpan.FromSeconds(4);
        if (_perEndpointTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(perEndpointTimeout));
    }

    public async Task<string?> QueryAsync(string proxyAddress, CancellationToken cancellationToken = default)
    {
        if (!TryParseProxy(proxyAddress, out var proxyUri)) return null;
        using var handler = new HttpClientHandler
        {
            Proxy = new WebProxy(proxyUri) { BypassProxyOnLocal = false },
            UseProxy = true,
            AllowAutoRedirect = false,
            UseCookies = false
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TsubasaDesk-NodeTest/1.0");
        foreach (var endpoint in _endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_perEndpointTimeout);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode) continue;
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: false);
                var buffer = new char[256];
                var read = await reader.ReadAsync(buffer.AsMemory(), timeout.Token);
                var text = new string(buffer, 0, read).Trim();
                if (IPAddress.TryParse(text, out var address)) return address.ToString();
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            catch (HttpRequestException) { }
            catch (IOException) { }
            catch (SocketException) { }
        }
        return null;
    }

    private static bool TryParseProxy(string proxyAddress, out Uri proxyUri)
    {
        proxyUri = null!;
        if (string.IsNullOrWhiteSpace(proxyAddress)) return false;
        var text = proxyAddress.Trim();
        if (!text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var parsed)) return false;
        proxyUri = parsed;
        return (proxyUri.Scheme == Uri.UriSchemeHttp || proxyUri.Scheme == Uri.UriSchemeHttps) &&
               !string.IsNullOrEmpty(proxyUri.Host) && proxyUri.Port > 0;
    }
}
