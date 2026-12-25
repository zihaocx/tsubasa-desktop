using System.Net;
using System.Text;
using TsubasaDesk.Core.Models;

namespace TsubasaDesk.Core.Networking;

public sealed class SubscriptionFormatException : Exception
{
    public SubscriptionFormatException(string message) : base(message) { }
    public SubscriptionFormatException(string message, Exception inner) : base(message, inner) { }
}

public sealed record SubscriptionParseResult(IReadOnlyList<TunnelProfile> Profiles, IReadOnlyList<string> Warnings);

/// <summary>
/// Parses Yamabiko/Tsubasa subscriptions: newline-separated tsubasa:// URIs,
/// optionally wrapped as base64. Both official direct links and the desktop
/// client's legacy import links are accepted.
/// </summary>
public static class SubscriptionParser
{
    public const int MaxBodyBytes = 4 * 1024 * 1024;
    public const int MaxNodes = 4096;

    public static SubscriptionParseResult Parse(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) throw new SubscriptionFormatException("订阅内容为空。");
        if (Encoding.UTF8.GetByteCount(body) > MaxBodyBytes) throw new SubscriptionFormatException("订阅内容超过 4 MB 上限。");
        var text = DecodeBase64IfNeeded(body.Trim());
        var profiles = new List<TunnelProfile>();
        var warnings = new List<string>();
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (!line.StartsWith("tsubasa", StringComparison.OrdinalIgnoreCase)) continue;
            if (LinkCodec.TryDecode(line, out var profile, out var error) && profile is not null)
            {
                profiles.Add(profile);
                if (profiles.Count > MaxNodes) throw new SubscriptionFormatException($"订阅节点数量超过 {MaxNodes} 上限。");
            }
            else
            {
                warnings.Add($"第 {index + 1} 行：{error ?? "无法识别的节点链接"}");
            }
        }
        if (profiles.Count == 0)
        {
            throw new SubscriptionFormatException(warnings.Count > 0
                ? "订阅中发现节点链接，但均无法导入：" + warnings[0]
                : "订阅中没有找到可导入的 tsubasa:// 节点链接。");
        }
        return new SubscriptionParseResult(profiles, warnings);
    }

    private static string DecodeBase64IfNeeded(string text)
    {
        if (text.Contains("tsubasa://", StringComparison.OrdinalIgnoreCase)) return text;
        var compact = new string(text.Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (compact.Length < 8) return text;
        var normalized = compact.Replace('-', '+').Replace('_', '/');
        normalized = normalized.TrimEnd('=');
        normalized = normalized.PadRight(normalized.Length + (4 - normalized.Length % 4) % 4, '=');
        try
        {
            var bytes = Convert.FromBase64String(normalized);
            if (bytes.Length > MaxBodyBytes) return text;
            var decoded = new UTF8Encoding(false, true).GetString(bytes);
            return decoded.Contains("tsubasa://", StringComparison.OrdinalIgnoreCase) ? decoded : text;
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            return text;
        }
    }
}

public sealed class SubscriptionClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public SubscriptionClient(HttpClient? client = null)
    {
        if (client is not null)
        {
            _http = client;
            _ownsClient = false;
        }
        else
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = true };
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsClient = true;
        }
    }

    public async Task<SubscriptionParseResult> FetchAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new SubscriptionFormatException("订阅地址必须是 http:// 或 https:// 开头的完整链接。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("TsubasaDesk-Subscription/1.0");
            request.Headers.Accept.ParseAdd("text/plain, */*");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
                throw new SubscriptionFormatException($"订阅服务器返回 HTTP {(int)response.StatusCode}，请检查链接或稍后重试。");
            var declared = response.Content.Headers.ContentLength;
            if (declared.HasValue && declared.Value > SubscriptionParser.MaxBodyBytes)
                throw new SubscriptionFormatException("订阅内容超过 4 MB 上限。");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[65536];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, timeout.Token);
                if (read == 0) break;
                if (buffer.Length + read > SubscriptionParser.MaxBodyBytes)
                    throw new SubscriptionFormatException("订阅内容超过 4 MB 上限。");
                buffer.Write(chunk, 0, read);
            }
            string body;
            try { body = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length); }
            catch (DecoderFallbackException) { throw new SubscriptionFormatException("订阅内容不是有效的 UTF-8 文本。"); }
            return SubscriptionParser.Parse(body);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SubscriptionFormatException("获取订阅超时，请检查网络或订阅地址后重试。");
        }
        catch (HttpRequestException ex)
        {
            throw new SubscriptionFormatException("无法获取订阅：" + ex.Message, ex);
        }
        catch (IOException ex)
        {
            throw new SubscriptionFormatException("读取订阅失败：" + ex.Message, ex);
        }
    }

    public void Dispose()
    {
        if (_ownsClient) _http.Dispose();
    }
}
