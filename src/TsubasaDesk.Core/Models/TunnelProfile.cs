using System.Text.Json.Serialization;
using TsubasaDesk.Core.Routing;

namespace TsubasaDesk.Core.Models;

/// <summary>
/// The settings carried by a Tsubasa share payload. Defaults follow the
/// Android client's <c>TunnelProfile.fromJson</c> so older payloads stay valid.
/// </summary>
public sealed class TunnelProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = "Tsubasa";
    public List<string> Servers { get; set; } = [];
    public string Password { get; set; } = "";
    public bool Fec { get; set; } = true;
    public int FecGen { get; set; } = 16;
    public int FecMin { get; set; }
    public double FecTarget { get; set; } = 0.001;
    public bool Harq { get; set; } = true;
    public int Paths { get; set; } = 4;
    public bool Obfs { get; set; }
    public string ObfsPrefix { get; set; } = "none";
    public string Transport { get; set; } = "udp";
    /// <summary>Official-node browser handshake camouflage: "", "quic" (UDP), or "tls" (TCP).</summary>
    public string Look { get; set; } = "";
    /// <summary>Server name carried by an official node's sni= parameter.</summary>
    public string Sni { get; set; } = "";
    /// <summary>Server core version advertised by newer Android / one-click links (e.g. 312.25).</summary>
    public string ServerCore { get; set; } = "";
    /// <summary>Number of consecutive server UDP ports for port hopping; 0 means unknown/off. Core discovers it.</summary>
    public int ServerPorts { get; set; }
    public int WireMtu { get; set; } = 1452;
    public int TunMtu { get; set; } = 1380;
    public string TunAddr { get; set; } = "10.9.0.2/24";
    public string TunAddr6 { get; set; } = "fd09::2/64";
    public List<string> Dns { get; set; } = ["1.1.1.1"];
    public bool BlockIPv6 { get; set; } = true;
    public bool Calibrate { get; set; } = true;
    public bool Pmtu { get; set; } = true;
    public bool Reorder { get; set; } = true;
    public int KeepaliveSeconds { get; set; } = 15;
    public int HopSeconds { get; set; }
    /// <summary>Local preference: let Windows apps use our protected HTTP/SOCKS5 listener while connected.</summary>
    public bool AutoSystemProxy { get; set; } = true;
    /// <summary>Local preference: route mainland-China destinations direct and send everything else through the tunnel.</summary>
    public bool BypassMainland { get; set; } = true;
    /// <summary>Explicit routing mode; null in old vaults is derived from BypassMainland (true → Rule, false → Global).</summary>
    public ProfileRoutingMode? RoutingMode { get; set; }

    [JsonIgnore]
    public ProfileRoutingMode EffectiveRoutingMode => RoutingMode ?? (BypassMainland ? ProfileRoutingMode.Rule : ProfileRoutingMode.Global);
    [JsonIgnore]
    public string RoutingModeText => EffectiveRoutingMode switch
    {
        ProfileRoutingMode.Rule => "规则分流",
        ProfileRoutingMode.Global => "全局代理",
        _ => "全部直连"
    };

    [JsonIgnore] public string Endpoint => Servers.Count > 0 ? Servers[0] : "未配置地址";
    [JsonIgnore] public string IdShort => Id.Length > 8 ? Id[..8] : Id;
    [JsonIgnore] public string FecBadge => Fec ? $"FEC · {Paths} 路" : "无纠错";
    [JsonIgnore] public bool HasLook => !string.IsNullOrWhiteSpace(Look);
    [JsonIgnore] public string TransportBadge => HasLook ? $"{Transport.ToUpperInvariant()} · {Look.ToUpperInvariant()}" : Transport.ToUpperInvariant();
    [JsonIgnore] public string ObfsBadge => Obfs ? "TLS 混淆" : HasLook ? $"{Look.ToUpperInvariant()} 伪装" : "";
    [JsonIgnore] public string ProtectionLabel => HasLook ? "流量伪装" : "TLS 混淆";
    [JsonIgnore] public List<string> Badges
    {
        get
        {
            var badges = new List<string> { FecBadge, TransportBadge };
            if (Obfs || HasLook) badges.Add(ObfsBadge);
            return badges;
        }
    }
    [JsonIgnore] public string FecStateText => Fec ? "已开启" : "已关闭";
    [JsonIgnore] public string ObfsStateText => Obfs ? "已开启 · TLS" : HasLook ? $"已开启 · {Look.ToUpperInvariant()}" : "已关闭";
    [JsonIgnore] public string ServerCountText => Servers.Count > 1 ? $"{Servers.Count} 个出口" : "单出口";
    [JsonIgnore] public string PathsText => $"{Paths} 路";
    [JsonIgnore] public string FecDetailText => Fec ? $"Gen {FecGen} · {Paths} 路" : "未启用";
    [JsonIgnore] public string MtuText => $"{TunMtu} / {WireMtu}";
    [JsonIgnore] public string ServerCoreText => string.IsNullOrWhiteSpace(ServerCore) ? "" : $"服务端核心 {ServerCore}";
    [JsonIgnore] public string Initials => BuildInitials(Name);
    [JsonIgnore] public int AvatarIndex => (StableHash(string.IsNullOrWhiteSpace(Name) ? Id : Name) & 0x7fffffff) % 6;

    public TunnelProfile Clone()
    {
        return new TunnelProfile
        {
            Id = Id,
            Name = Name,
            Servers = [.. Servers],
            Password = Password,
            Fec = Fec,
            FecGen = FecGen,
            FecMin = FecMin,
            FecTarget = FecTarget,
            Harq = Harq,
            Paths = Paths,
            Obfs = Obfs,
            ObfsPrefix = ObfsPrefix,
            Transport = Transport,
            Look = Look,
            Sni = Sni,
            ServerCore = ServerCore,
            ServerPorts = ServerPorts,
            WireMtu = WireMtu,
            TunMtu = TunMtu,
            TunAddr = TunAddr,
            TunAddr6 = TunAddr6,
            Dns = [.. Dns],
            BlockIPv6 = BlockIPv6,
            Calibrate = Calibrate,
            Pmtu = Pmtu,
            Reorder = Reorder,
            KeepaliveSeconds = KeepaliveSeconds,
            HopSeconds = HopSeconds,
            AutoSystemProxy = AutoSystemProxy,
            BypassMainland = BypassMainland,
            RoutingMode = RoutingMode
        };
    }

    /// <summary>
    /// Yamabiko 312.25 removed its old TCP transport: tcp/auto are read as udp.
    /// This client mirrors that compatibility rule when loading old links/vaults.
    /// </summary>
    public static string NormalizeTransport(string? value)
    {
        var transport = (value ?? "").Trim().ToLowerInvariant();
        return transport is "" or "tcp" or "auto" ? "udp" : transport;
    }

    /// <summary>
    /// The old TCP channel carried the TLS look. Yamabiko 312.25 reads that
    /// channel as UDP and upgrades its TLS look to QUIC (see subscribe.ParseURI
    /// and configLook in the upstream sources).
    /// </summary>
    public static string NormalizeLook(string? value, string? originalTransport, string normalizedTransport)
    {
        var look = (value ?? "").Trim().ToLowerInvariant();
        var transport = (originalTransport ?? "").Trim().ToLowerInvariant();
        return look == "tls" && transport is "tcp" or "auto" && normalizedTransport == "udp"
            ? "quic"
            : look;
    }

    /// <summary>Migrates a profile saved or shared by the pre-312.25 client in place.</summary>
    public void ApplyTransportCompatibility()
    {
        var original = Transport;
        Transport = NormalizeTransport(original);
        Look = NormalizeLook(Look, original, Transport);
    }

    private static string BuildInitials(string name)
    {
        var clean = name.Trim();
        if (clean.Length == 0) return "TS";
        var tokens = clean.Split([' ', '\t', '-', '_', '·', '|', '/', '.'], StringSplitOptions.RemoveEmptyEntries);
        var last = tokens.Length > 0 ? tokens[^1] : clean;
        if (last.Length <= 3 && last.All(c => char.IsUpper(c) || char.IsDigit(c))) return last;
        if (clean.Any(c => c >= 0x2E80))
        {
            var info = new System.Globalization.StringInfo(clean);
            var first = info.SubstringByTextElements(0, 1);
            return info.LengthInTextElements > 1 ? first + info.SubstringByTextElements(1, 1) : first;
        }
        if (tokens.Length >= 2)
        {
            var a = tokens[0][0];
            var b = last[0];
            return $"{a}{b}".ToUpperInvariant();
        }
        var letters = new string(clean.Where(char.IsLetterOrDigit).ToArray());
        return letters[..Math.Min(2, letters.Length)].ToUpperInvariant();
    }

    private static int StableHash(string text)
    {
        unchecked
        {
            var hash = 17;
            foreach (var c in text) hash = hash * 31 + c;
            return hash;
        }
    }
}
