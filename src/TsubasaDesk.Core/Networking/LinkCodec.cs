using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using TsubasaDesk.Core.Models;

namespace TsubasaDesk.Core.Networking;

public sealed class LinkFormatException(string message) : Exception(message);

/// <summary>
/// Decodes both share-link formats: the official Yamabiko links
/// (<c>tsubasa://password@host:port?look=…&amp;sni=…#name</c>) and the
/// zihaocx/tsubasa-android <c>tsubasa://import/v1/&lt;base64url(JSON)&gt;</c>
/// payload. Encode keeps emitting the private backup payload so the desktop
/// client's additional FEC, MTU and routing settings survive a round trip.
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

        var trimmed = rawLink.Trim();
        if (trimmed.StartsWith("tsubasa://", StringComparison.OrdinalIgnoreCase) && !LooksLikeLegacyShare(trimmed))
        {
            // Chat clients may hard-wrap an official link at display width.
            // Percent escapes, not literal whitespace, encode spaces in its fields.
            var unwrapped = new string(trimmed.Where(c => !char.IsWhiteSpace(c)).ToArray());
            return DecodeOfficial(unwrapped);
        }
        return DecodeLegacy(rawLink);
    }

    private static TunnelProfile DecodeLegacy(string rawLink)
    {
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
        // Private links are also an import/export format. Emit the migrated
        // transport/look pair so another install sees the same UDP/QUIC node.
        var normalized = profile.Clone();
        normalized.ApplyTransportCompatibility();
        var json = JsonSerializer.Serialize(normalized, JsonOptions);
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
        // Yamabiko 312.25 removed the old tcp/auto transports and reads them as udp.
        var transport = TunnelProfile.NormalizeTransport(p.Transport);
        var look = TunnelProfile.NormalizeLook(p.Look, p.Transport, transport);
        if (transport is "faketcp" or "faketcp-auto")
            errors.Add($"当前版本仅支持 UDP；transport={transport} 需要 WinDivert 驱动与管理员权限，暂不支持（计划 v1.0 提供）。");
        else if (transport != "udp")
            errors.Add($"当前版本仅支持 UDP 传输，链接中为「{p.Transport}」。");
        if (look is not ("" or "quic" or "tls"))
            errors.Add($"流量伪装类型仅支持 quic 或 tls，链接中为「{p.Look}」。");
        var sni = p.Sni?.Trim() ?? "";
        if (sni.Length > 253 || sni.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            errors.Add("SNI 服务器名称格式不正确。");
        if (look.Length > 0)
        {
            if (sni.Length == 0) errors.Add($"使用 {look.ToUpperInvariant()} 流量伪装时必须提供服务器名称（sni）。");
            if (look == "quic" && transport is not ("udp" or "faketcp-auto"))
                errors.Add("look=quic 只能搭配 udp 或 faketcp-auto 传输。");
            if (look == "tls")
            {
                if (transport != "faketcp")
                    errors.Add("look=tls 仅适用于 fake-TCP（需要 WinDivert 与管理员权限），当前版本仅支持 UDP，暂不支持（计划 v1.0 提供）。");
            }
            if (p.Obfs) errors.Add("流量伪装与 TLS 混淆不能同时启用，请使用节点链接提供的配置。");
        }
        if (p.ServerPorts is < 0 or > 64) errors.Add("服务端连续端口数 serverPorts 必须在 0–64 之间。");
        if ((p.ServerCore ?? "").Length > 64 || (p.ServerCore ?? "").Any(c => char.IsControl(c)))
            errors.Add("服务端核心版本字段 serverCore 格式无效。");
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
            Look = OptString(r, "look", ""),
            Sni = FirstNonEmpty(OptString(r, "sni", ""), OptString(r, "lookName", "")),
            ServerCore = OptString(r, "serverCore", "").Trim(),
            ServerPorts = OptInt(r, "serverPorts", 0),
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
        p.ApplyTransportCompatibility();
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

    private static bool LooksLikeLegacyShare(string trimmed)
    {
        var compact = new string(trimmed.Where(c => !char.IsWhiteSpace(c)).ToArray());
        try
        {
            if (!Uri.TryCreate(compact, UriKind.Absolute, out var uri))
                return compact.StartsWith("tsubasa://import", StringComparison.OrdinalIgnoreCase);
            // Official links carry the access password as URI userinfo. The
            // private share format never does, even though its old "?data="
            // form may use a non-import hostname.
            if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
            if (uri.Host.Equals("import", StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrEmpty(uri.Query))
            {
                foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    var key = eq < 0 ? pair : pair[..eq];
                    if (key is "d" or "data") return true;
                }
            }
            return false;
        }
        catch (UriFormatException)
        {
            return compact.StartsWith("tsubasa://import", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Imports the official Yamabiko/server link, for example
    /// <c>tsubasa://p%40ss@host:443?ip=10.9.0.2%2F24&amp;look=quic&amp;sni=www.example.org#Name</c>.
    /// Transport, obfuscation, camouflage and client address are mapped to the
    /// legacy single-exit fields supported by our bundled engine's SOCKS mode.
    /// </summary>
    private static TunnelProfile DecodeOfficial(string raw)
    {
        try
        {
            // System.Uri tolerates and canonicalizes a stray percent sign
            // (for example "%ZZ" becomes "%25ZZ"). The official Go generator
            // never emits that; validate the original wire text so a mangled
            // credential or server name is reported instead of silently used.
            for (var i = 0; i < raw.Length; i++)
            {
                if (raw[i] != '%') continue;
                if (i + 2 >= raw.Length || !Uri.IsHexDigit(raw[i + 1]) || !Uri.IsHexDigit(raw[i + 2]))
                    throw new UriFormatException("Invalid percent escape.");
                i += 2;
            }
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || !uri.Scheme.Equals("tsubasa", StringComparison.OrdinalIgnoreCase))
                throw new LinkFormatException("官方节点链接格式不正确，应形如 tsubasa://密码@服务器:端口?参数#名称。");
            if (string.IsNullOrEmpty(uri.Host))
                throw new LinkFormatException("官方节点链接缺少服务器地址，应为 host:port（IPv6 使用 [地址]:端口）。");
            if (uri.Port is < 1 or > 65535)
                throw new LinkFormatException("官方节点链接的服务器地址必须明确写出端口（1–65535）。");

            var server = uri.GetComponents(UriComponents.HostAndPort, UriFormat.UriEscaped);
            if (string.IsNullOrWhiteSpace(server) || !server.Contains(':'))
                throw new LinkFormatException("官方节点链接缺少服务器端口，应为 host:port。");

            var password = PercentDecode(uri.UserInfo, plusAsSpace: false);
            var fragment = uri.Fragment.Length > 1 ? uri.Fragment[1..] : "";
            var name = PercentDecode(fragment, plusAsSpace: false);
            if (string.IsNullOrWhiteSpace(name)) name = server;

            var query = ParseQuery(uri.Query);
            var transport = QueryValue(query, "transport").Trim().ToLowerInvariant();
            if (transport.Length == 0) transport = "udp";
            var look = QueryValue(query, "look").Trim().ToLowerInvariant();
            // 312.25 reads the removed TCP channel as UDP. Its TLS look was
            // upgraded to the QUIC look on UDP by the official parser.
            if (transport == "tcp")
            {
                transport = "udp";
                if (look == "tls") look = "quic";
            }
            if (transport is not ("udp" or "faketcp" or "faketcp-auto"))
            {
                throw new LinkFormatException($"官方节点链接的 transport 参数无效：「{transport}」。");
            }
            if (transport is "faketcp" or "faketcp-auto")
                throw new LinkFormatException($"该节点使用 {transport} 传输，需要 WinDivert 驱动与管理员权限，当前版本暂不支持（计划 v1.0 提供）。");

            var obfs = QueryValue(query, "obfs").ToLowerInvariant();
            if (obfs is not ("" or "none" or "tls"))
                throw new LinkFormatException($"官方节点链接的 obfs 参数无效：「{obfs}」，仅支持 tls 或 none。");

            if (look is not ("" or "quic" or "tls"))
                throw new LinkFormatException($"官方节点链接的 look 参数无效：「{look}」，仅支持 quic 或 tls。");

            var via = QueryValue(query, "via");
            if (via.Length > 0)
                throw new LinkFormatException("该节点使用中继链（via），当前版本暂不支持这种官方节点。");

            var profile = new TunnelProfile
            {
                Name = name,
                Servers = [server],
                Password = password,
                Transport = transport,
                Obfs = obfs == "tls",
                ObfsPrefix = obfs == "tls" ? "tls" : "none",
                Look = look,
                Sni = look.Length == 0 ? "" : QueryValue(query, "sni").Trim()
            };

            var address = QueryValue(query, "ip").Trim();
            if (address.Length > 0) profile.TunAddr = ParseOfficialTunnelAddress(address);
            var extraAddresses = QueryValue(query, "also").Trim();
            if (extraAddresses.Length > 0)
                ValidateAlsoEndpoints(extraAddresses, uri.Port);

            var errors = Validate(profile);
            if (errors.Count > 0) throw new LinkFormatException(errors[0]);
            return profile;
        }
        catch (UriFormatException)
        {
            throw new LinkFormatException("官方节点链接中的转义或地址格式不正确。");
        }
    }

    private static Dictionary<string, string> ParseQuery(string rawQuery)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in rawQuery.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var rawKey = eq < 0 ? pair : pair[..eq];
            var rawValue = eq < 0 ? "" : pair[(eq + 1)..];
            var key = PercentDecode(rawKey, plusAsSpace: true);
            // Go's url.Values.Get returns the first value for a repeated key.
            if (!values.ContainsKey(key)) values[key] = PercentDecode(rawValue, plusAsSpace: true);
        }
        return values;
    }

    private static string QueryValue(Dictionary<string, string> query, string key) =>
        query.TryGetValue(key, out var value) ? value : "";

    private static string PercentDecode(string input, bool plusAsSpace)
    {
        var wire = plusAsSpace ? input.Replace('+', ' ') : input;
        for (var i = 0; i < wire.Length; i++)
        {
            if (wire[i] != '%') continue;
            if (i + 2 >= wire.Length || !Uri.IsHexDigit(wire[i + 1]) || !Uri.IsHexDigit(wire[i + 2]))
                throw new UriFormatException("Incomplete percent escape.");
            i += 2;
        }
        return Uri.UnescapeDataString(wire);
    }

    private static string FirstNonEmpty(string first, string second) =>
        (string.IsNullOrWhiteSpace(first) ? second : first).Trim();

    /// <summary>
    /// Yamabiko's SOCKS mode accepts only the legacy exits/server model and
    /// cannot attach extra paths to a node. Keep official also= links importable
    /// through their primary address, but reject malformed extra paths exactly
    /// as the 312.25 parser does instead of storing endpoints that would never
    /// be dialled.
    /// </summary>
    private static void ValidateAlsoEndpoints(string raw, int defaultPort)
    {
        var items = raw.Split(',', StringSplitOptions.TrimEntries);
        foreach (var item in items)
            _ = ParseAlsoEndpoint(item, defaultPort);
    }

    private static string ParseAlsoEndpoint(string raw, int defaultPort)
    {
        var value = raw.Trim();
        if (value.Length == 0) throw new LinkFormatException("also 参数包含空地址。");
        string host;
        var port = defaultPort;
        if (value.StartsWith('['))
        {
            var close = value.IndexOf(']');
            if (close <= 1) throw new LinkFormatException($"also 地址「{value}」格式不正确。");
            host = value[1..close];
            var rest = value[(close + 1)..];
            if (rest.Length > 0 &&
                (!rest.StartsWith(':') || !int.TryParse(rest[1..], NumberStyles.None, CultureInfo.InvariantCulture, out port)))
                throw new LinkFormatException($"also 地址「{value}」的端口无效。");
            if (!IPAddress.TryParse(host, out var bracketed) || bracketed.AddressFamily != AddressFamily.InterNetworkV6)
                throw new LinkFormatException($"also 地址「{value}」不是有效的 IPv6 地址。");
        }
        else
        {
            var colons = value.Count(c => c == ':');
            if (colons == 1)
            {
                var colon = value.IndexOf(':');
                host = value[..colon];
                if (!int.TryParse(value[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port))
                    throw new LinkFormatException($"also 地址「{value}」的端口无效。");
                if (!IPAddress.TryParse(host, out var ipv4) || ipv4.AddressFamily != AddressFamily.InterNetwork)
                    throw new LinkFormatException($"also 地址「{value}」必须是 IP 地址或 IP:端口。");
            }
            else
            {
                host = value;
                if (colons > 1)
                {
                    if (!IPAddress.TryParse(host, out var ipv6) || ipv6.AddressFamily != AddressFamily.InterNetworkV6)
                        throw new LinkFormatException($"also 地址「{value}」格式不正确（IPv6 可写成 [地址]:端口）。");
                }
                else if (!IPAddress.TryParse(host, out var ipv4) || ipv4.AddressFamily != AddressFamily.InterNetwork)
                    throw new LinkFormatException($"also 地址「{value}」必须是 IP 地址或 IP:端口。");
            }
        }
        if (port is < 1 or > 65535) throw new LinkFormatException($"also 地址「{value}」的端口无效。");
        return host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
    }

    private static string ParseOfficialTunnelAddress(string raw)
    {
        // Official peers may advertise IPv4 and IPv6 as a comma-separated
        // list. This client's local SOCKS stack uses the IPv4 inner address.
        var parts = raw.Split(',', StringSplitOptions.TrimEntries);
        var ipv4 = parts.FirstOrDefault(p => !p.Contains(':'));
        if (ipv4 is null)
            throw new LinkFormatException("该官方节点未提供可用的 IPv4 隧道地址，当前版本暂不支持纯 IPv6 内网地址。");
        var slash = ipv4.IndexOf('/');
        if (slash <= 0 || slash != ipv4.LastIndexOf('/') ||
            !IPAddress.TryParse(ipv4[..slash], out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            !int.TryParse(ipv4[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var bits) || bits is < 1 or > 32)
            throw new LinkFormatException($"官方节点链接的 ip 参数不是有效的 IPv4 CIDR：「{raw}」。");

        var octets = address.GetAddressBytes();
        var value = ((uint)octets[0] << 24) | ((uint)octets[1] << 16) | ((uint)octets[2] << 8) | octets[3];
        var mask = bits == 32 ? uint.MaxValue : uint.MaxValue << (32 - bits);
        var network = value & mask;
        if (value == 0 || value == uint.MaxValue || (address.GetAddressBytes()[0] & 0xF0) == 0xE0)
            throw new LinkFormatException($"官方节点链接的 ip 参数不是可用的隧道主机地址：「{raw}」。");
        if (bits <= 30 && (value == network || value == (network | ~mask)))
            throw new LinkFormatException($"官方节点链接的 ip 参数是网络或广播地址，当前版本无法自动分配多客户端地址：「{raw}」。");

        // Keep the dotted IPv4 host and prefix length from the official link.
        return $"{ipv4[..slash]}/{bits}";
    }
}
