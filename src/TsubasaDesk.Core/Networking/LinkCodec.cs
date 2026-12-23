using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using TsubasaDesk.Core.Models;

namespace TsubasaDesk.Core.Networking;

public sealed class LinkFormatException(string message) : Exception(message);

/// <summary>
/// Decodes the share links produced by zihaocx/tsubasa-android
/// (<c>tsubasa://import/v1/&lt;base64url(JSON)&gt;</c>) and encodes the same
/// canonical format for backups.
/// </summary>
public static class LinkCodec
{
    public const string ImportPrefix = "tsubasa://import/v1/";
    public const int NameMaxLength = 80;
    public const int WireMtuMin = 576, WireMtuMax = 9000;
    public const int TunMtuMin = 576, TunMtuMax = 9000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static TunnelProfile Decode(string? rawLink)
    {
        if (string.IsNullOrWhiteSpace(rawLink)) throw new LinkFormatException("请先粘贴一条 Tsubasa 分享链接。");

        // Links are often wrapped by chat clients; whitespace is never payload.
        var compact = new string(rawLink.Where(c => !char.IsWhiteSpace(c)).ToArray());
        var payload = ExtractPayload(compact);
        var bytes = DecodeBase64Url(payload);
        string json;
        try { json = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new LinkFormatException("链接解码后不是有效的 UTF-8 文本。"); }
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new LinkFormatException("节点数据格式不正确，应为 JSON 对象。");
            var profile = ParseProfile(doc.RootElement);
            var errors = Validate(profile);
            if (errors.Count > 0) throw new LinkFormatException(errors[0]);
            return profile;
        }
        catch (JsonException) { throw new LinkFormatException("链接中的节点数据不是有效的 JSON。"); }
        catch (InvalidOperationException) { throw new LinkFormatException("节点数据中存在无法识别的字段类型。"); }
        catch (FormatException) { throw new LinkFormatException("节点数据中的数字格式不正确。"); }
        catch (OverflowException) { throw new LinkFormatException("节点数据中的数值超出允许范围。"); }
    }

    public static bool TryDecode(string? rawLink, out TunnelProfile? profile, out string? error)
    {
        try
        {
            profile = Decode(rawLink);
            error = null;
            return true;
        }
        catch (LinkFormatException ex)
        {
            profile = null;
            error = ex.Message;
            return false;
        }
    }

    public static string Encode(TunnelProfile profile)
    {
        var errors = Validate(profile);
        if (errors.Count > 0) throw new LinkFormatException(errors[0]);
        var json = JsonSerializer.Serialize(profile, JsonOptions);
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return ImportPrefix + payload;
    }

    public static IReadOnlyList<string> Validate(TunnelProfile p)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(p.Name) || p.Name.Trim().Length > NameMaxLength)
            errors.Add($"节点名称不能为空，且不能超过 {NameMaxLength} 个字符。");
        if (string.IsNullOrEmpty(p.Password))
            errors.Add("节点密码不能为空，请检查链接是否完整。");
        if (p.Servers is null || p.Servers.Count == 0)
            errors.Add("至少需要一个服务器地址（host:port）。");
        else
        {
            for (var i = 0; i < p.Servers.Count; i++)
            {
                var s = p.Servers[i]?.Trim() ?? "";
                var colon = s.LastIndexOf(':');
                if (colon <= 0 || colon >= s.Length - 1 || s.Any(char.IsWhiteSpace))
                {
                    errors.Add($"服务器地址「{s}」格式不正确，应为 host:port（IPv6 使用 [地址]:端口）。");
                    continue;
                }
                if (!int.TryParse(s[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
                    errors.Add($"服务器地址「{s}」的端口必须在 1–65535 之间。");
            }
        }
        if (!string.Equals(p.Transport, "udp", StringComparison.OrdinalIgnoreCase))
            errors.Add($"当前版本仅支持 UDP 传输，链接中为「{p.Transport}」。");
        if (p.FecGen is < 0 or > 255) errors.Add("FEC 分组大小必须在 0–255 之间。");
        if (p.FecMin < 0 || p.FecMin > p.FecGen) errors.Add("FEC 最小冗余不能小于 0 或大于分组大小。");
        if (double.IsNaN(p.FecTarget) || double.IsInfinity(p.FecTarget) || p.FecTarget < 0 || p.FecTarget >= 1)
            errors.Add("FEC 目标残损率必须在 0（含）到 1（不含）之间。");
        if (p.Paths is < 1 or > 16) errors.Add("并发路径数必须在 1–16 之间。");
        if (p.WireMtu is < WireMtuMin or > WireMtuMax) errors.Add($"线路 MTU 必须在 {WireMtuMin}–{WireMtuMax} 之间。");
        if (p.TunMtu is < TunMtuMin or > TunMtuMax) errors.Add($"隧道 MTU 必须在 {TunMtuMin}–{TunMtuMax} 之间。");
        if (string.IsNullOrWhiteSpace(p.TunAddr) || !p.TunAddr.Contains('/')) errors.Add("隧道地址必须使用 CIDR 格式，例如 10.9.0.2/24。");
        if (p.ObfsPrefix is not ("none" or "tls")) errors.Add("混淆前缀仅支持 none 或 tls。");
        if (p.KeepaliveSeconds is < 1 or > 3600) errors.Add("心跳间隔必须在 1–3600 秒之间。");
        if (p.HopSeconds is < 0 or > 86400) errors.Add("换路间隔必须在 0–86400 秒之间。");
        if (p.Dns is null || p.Dns.Count > 4) errors.Add("DNS 服务器最多配置 4 个。");
        return errors;
    }

    private static string ExtractPayload(string compact)
    {
        if (!compact.StartsWith("tsubasa://", StringComparison.OrdinalIgnoreCase))
        {
            if (compact.Contains("://")) throw new LinkFormatException("无法识别此链接。请粘贴 tsubasa:// 开头的分享链接。");
            return compact;
        }
        string? payload = null;
        if (Uri.TryCreate(compact, UriKind.Absolute, out var uri))
        {
            if (uri.Host.Equals("import", StringComparison.OrdinalIgnoreCase))
            {
                var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[0].Equals("v1", StringComparison.OrdinalIgnoreCase)) payload = parts[1];
            }
            if (payload is null && !string.IsNullOrEmpty(uri.Query))
            {
                foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = Uri.UnescapeDataString(pair[..eq]);
                    if (key is "d" or "data")
                    {
                        payload = Uri.UnescapeDataString(pair[(eq + 1)..]);
                        if (payload.Length > 0) break;
                    }
                }
            }
        }
        if (string.IsNullOrWhiteSpace(payload)) throw new LinkFormatException("无法从链接中读取节点数据，请确认链接完整。");
        return payload;
    }

    private static byte[] DecodeBase64Url(string input)
    {
        var normalized = input.TrimEnd('=').Replace('-', '+').Replace('_', '/');
        if (normalized.Length == 0 || normalized.Length % 4 == 1) throw new LinkFormatException("链接中的 Base64 节点数据不完整。");
        normalized = normalized.PadRight(normalized.Length + (4 - normalized.Length % 4) % 4, '=');
        try { return Convert.FromBase64String(normalized); }
        catch (FormatException) { throw new LinkFormatException("链接中的节点数据不是有效的 Base64 编码。"); }
    }

    private static TunnelProfile ParseProfile(JsonElement r)
    {
        var p = new TunnelProfile
        {
            Id = OptString(r, "id", ""),
            Name = OptString(r, "name", "Tsubasa"),
            Password = OptString(r, "password", ""),
            Fec = OptBool(r, "fec", true),
            FecGen = OptInt(r, "fecGen", 16),
            FecMin = OptInt(r, "fecMin", 0),
            FecTarget = OptDouble(r, "fecTarget", 0.001),
            Harq = OptBool(r, "harq", true),
            Paths = OptInt(r, "paths", 4),
            Obfs = OptBool(r, "obfs", false),
            ObfsPrefix = OptString(r, "obfsPrefix", "none"),
            Transport = OptString(r, "transport", "udp"),
            WireMtu = OptInt(r, "wireMtu", 1452),
            TunMtu = OptInt(r, "tunMtu", 1380),
            TunAddr = OptString(r, "tunAddr", "10.9.0.2/24"),
            TunAddr6 = OptString(r, "tunAddr6", "fd09::2/64"),
            BlockIPv6 = OptBool(r, "blockIPv6", true),
            Calibrate = OptBool(r, "calibrate", true),
            Pmtu = OptBool(r, "pmtu", true),
            Reorder = OptBool(r, "reorder", true),
            KeepaliveSeconds = OptInt(r, "keepaliveSeconds", 15),
            HopSeconds = OptInt(r, "hopSeconds", 0)
        };
        if (string.IsNullOrWhiteSpace(p.Id)) p.Id = Guid.NewGuid().ToString();
        if (string.IsNullOrWhiteSpace(p.Name)) p.Name = "Tsubasa";
        if (r.TryGetProperty("servers", out var servers) && servers.ValueKind == JsonValueKind.Array)
            foreach (var s in servers.EnumerateArray())
                if (s.ValueKind == JsonValueKind.String) p.Servers.Add(s.GetString()!.Trim());
        if (r.TryGetProperty("dns", out var dns) && dns.ValueKind == JsonValueKind.Array)
        {
            p.Dns = [];
            foreach (var d in dns.EnumerateArray())
                if (d.ValueKind == JsonValueKind.String) p.Dns.Add(d.GetString()!);
        }
        // The wire version is optional; v1 is the only version defined today.
        if (r.TryGetProperty("v", out var version) && version.ValueKind is JsonValueKind.Number or JsonValueKind.String)
        {
            var rawVersion = version.ValueKind == JsonValueKind.Number ? version.GetRawText() : version.GetString();
            if (rawVersion != "1") throw new LinkFormatException($"暂不支持此链接的协议版本（v{rawVersion}）。");
        }
        return p;
    }

    private static string OptString(JsonElement r, string key, string fallback)
    {
        if (!r.TryGetProperty(key, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? fallback,
            JsonValueKind.Null => fallback,
            _ => v.GetRawText()
        };
    }

    private static bool OptBool(JsonElement r, string key, bool fallback)
    {
        if (!r.TryGetProperty(key, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(v.GetString(), out var b) => b,
            _ => fallback
        };
    }

    private static int OptInt(JsonElement r, string key, int fallback)
    {
        if (!r.TryGetProperty(key, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) return s;
        return fallback;
    }

    private static double OptDouble(JsonElement r, string key, double fallback)
    {
        if (!r.TryGetProperty(key, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) return s;
        return fallback;
    }
}
