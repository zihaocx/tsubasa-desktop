using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.RegularExpressions;

namespace TsubasaDesk.Core.Routing;

public enum RouteAction
{
    /// <summary>Connect from this computer, without entering the encrypted tunnel.</summary>
    Direct,
    /// <summary>Send the destination, and for domains its DNS lookup, through the remote exit.</summary>
    Proxy,
}

/// <summary>
/// Offline, deterministic destination classifier modelled on v2rayN's
/// "bypass mainland" whitelist. It never performs DNS or network I/O.
/// Domain rules are checked before IP rules, and Google is proxied even when
/// a more general China rule also contains the name.
/// </summary>
public sealed class RouteDatabase
{
    private const string ResourceName = "TsubasaDesk.Core.Routing.routing-data.tsv.gz";
    private static readonly Lazy<RouteDatabase> Shared = new(LoadDefault, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly HashSet<string> _proxyExact;
    private readonly HashSet<string> _proxySuffix;
    private readonly List<string> _proxyKeywords;
    private readonly Regex[] _proxyRegex;
    private readonly HashSet<string> _directExact;
    private readonly HashSet<string> _directSuffix;
    private readonly List<string> _directKeywords;
    private readonly Regex[] _directRegex;
    private readonly (uint Start, uint End)[] _v4Direct;
    private readonly (UInt128 Start, UInt128 End)[] _v6Direct;

    public static RouteDatabase Default => Shared.Value;
    public int DirectDomainRuleCount { get; }
    public int ProxyDomainRuleCount { get; }
    public int Ipv4DirectRangeCount => _v4Direct.Length;
    public int Ipv6DirectRangeCount => _v6Direct.Length;

    private RouteDatabase(RouteData data)
    {
        _proxyExact = new(data.ProxyExact, StringComparer.OrdinalIgnoreCase);
        _proxySuffix = new(data.ProxySuffix, StringComparer.OrdinalIgnoreCase);
        _proxyKeywords = data.ProxyKeywords;
        _proxyRegex = Compile(data.ProxyRegex);
        _directExact = new(data.DirectExact, StringComparer.OrdinalIgnoreCase);
        _directSuffix = new(data.DirectSuffix, StringComparer.OrdinalIgnoreCase);
        _directKeywords = data.DirectKeywords;
        _directRegex = Compile(data.DirectRegex);
        _v4Direct = MergeV4(data.V4Direct);
        _v6Direct = MergeV6(data.V6Direct);
        DirectDomainRuleCount = data.DirectExact.Count + data.DirectSuffix.Count + data.DirectKeywords.Count + data.DirectRegex.Count;
        ProxyDomainRuleCount = data.ProxyExact.Count + data.ProxySuffix.Count + data.ProxyKeywords.Count + data.ProxyRegex.Count;
    }

    /// <summary>Classifies a destination hostname or an IPv4/IPv6 literal.</summary>
    public RouteAction Classify(string host)
    {
        var normalized = NormalizeHost(host);
        if (normalized.Length == 0) return RouteAction.Proxy;
        if (IPAddress.TryParse(normalized, out var address))
            return IsDirectAddress(address) ? RouteAction.Direct : RouteAction.Proxy;
        return IsDirectDomain(normalized) ? RouteAction.Direct : RouteAction.Proxy;
    }

    public bool IsDirectAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            uint value = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
            return InRanges(_v4Direct, value);
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return InRanges(_v6Direct, BinaryPrimitives.ReadUInt128BigEndian(address.GetAddressBytes()));
        return false;
    }

    private bool IsDirectDomain(string host)
    {
        // This priority matters: the generated v2rayN whitelist proxies
        // geosite:google before considering geosite:cn / geoip:cn.
        if (MatchesAny(host, _proxyExact, _proxySuffix, _proxyKeywords, _proxyRegex)) return false;
        return MatchesAny(host, _directExact, _directSuffix, _directKeywords, _directRegex);
    }

    private static bool MatchesAny(string host, HashSet<string> exact, HashSet<string> suffixes, List<string> keywords, Regex[] regex)
    {
        if (exact.Contains(host)) return true;
        foreach (var expression in regex)
        {
            try { if (expression.IsMatch(host)) return true; }
            catch (RegexMatchTimeoutException) { /* Untrusted data cannot stall the proxy loop. */ }
        }
        if (keywords.Count > 0)
            foreach (var keyword in keywords)
                if (host.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        // A geosite "domain" entry covers the name itself and all subdomains.
        for (var dot = host.IndexOf('.'); dot >= 0; dot = host.IndexOf('.', dot + 1))
            if (suffixes.Contains(host[(dot + 1)..])) return true;
        return suffixes.Contains(host);
    }

    internal static string NormalizeHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "";
        var value = host.Trim();
        if (value.StartsWith('[') && value.EndsWith(']')) value = value[1..^1];
        return value.TrimEnd('.').ToLowerInvariant();
    }

    private static Regex[] Compile(List<string> patterns) => patterns.Select(pattern => new Regex(
        pattern,
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(150))).ToArray();

    private static bool InRanges((uint Start, uint End)[] ranges, uint value)
    {
        int low = 0, high = ranges.Length - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) >> 1);
            if (value < ranges[middle].Start) high = middle - 1;
            else if (value > ranges[middle].End) low = middle + 1;
            else return true;
        }
        return false;
    }

    private static bool InRanges((UInt128 Start, UInt128 End)[] ranges, UInt128 value)
    {
        int low = 0, high = ranges.Length - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) >> 1);
            if (value < ranges[middle].Start) high = middle - 1;
            else if (value > ranges[middle].End) low = middle + 1;
            else return true;
        }
        return false;
    }

    private static (uint Start, uint End)[] MergeV4(List<(uint Start, uint End)> input)
    {
        input.Sort((a, b) => a.Start.CompareTo(b.Start));
        var result = new List<(uint Start, uint End)>();
        foreach (var item in input)
        {
            if (result.Count > 0)
            {
                var last = result[^1];
                if (item.Start <= last.End || (last.End != uint.MaxValue && item.Start == last.End + 1))
                {
                    result[^1] = (last.Start, item.End > last.End ? item.End : last.End);
                    continue;
                }
            }
            result.Add(item);
        }
        return [.. result];
    }

    private static (UInt128 Start, UInt128 End)[] MergeV6(List<(UInt128 Start, UInt128 End)> input)
    {
        input.Sort((a, b) => a.Start.CompareTo(b.Start));
        var result = new List<(UInt128 Start, UInt128 End)>();
        foreach (var item in input)
        {
            if (result.Count > 0)
            {
                var last = result[^1];
                if (item.Start <= last.End || (last.End != UInt128.MaxValue && item.Start == last.End + 1))
                {
                    result[^1] = (last.Start, item.End > last.End ? item.End : last.End);
                    continue;
                }
            }
            result.Add(item);
        }
        return [.. result];
    }

    private static RouteDatabase LoadDefault()
    {
        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"找不到内置分流规则资源：{ResourceName}");
        using var unzip = new GZipStream(resource, CompressionMode.Decompress);
        using var reader = new StreamReader(unzip);
        var data = new RouteData();
        if (reader.ReadLine() != "TSUBASA-ROUTE-V1") throw new InvalidDataException("内置分流规则版本不受支持。");
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            var parts = line.Split('\t');
            if (parts[0] == "D" && parts.Length == 4 && int.TryParse(parts[2], out var kind))
            {
                var proxy = parts[1] == "proxy";
                if (!proxy && parts[1] != "direct") throw new InvalidDataException("未知的分流动作。");
                switch (kind)
                {
                    case 1: (proxy ? data.ProxyRegex : data.DirectRegex).Add(parts[3]); break;
                    case 2: (proxy ? data.ProxySuffix : data.DirectSuffix).Add(parts[3]); break;
                    case 3: (proxy ? data.ProxyExact : data.DirectExact).Add(parts[3]); break;
                    case 0: (proxy ? data.ProxyKeywords : data.DirectKeywords).Add(parts[3]); break;
                }
                continue;
            }
            if (parts.Length == 3 && parts[1] == "direct" && parts[2].Contains('-'))
            {
                var bounds = parts[2].Split('-');
                if (bounds.Length != 2) throw new InvalidDataException("无效的分流 IP 范围。");
                if (parts[0] == "G4")
                {
                    if (!uint.TryParse(bounds[0], System.Globalization.NumberStyles.HexNumber, null, out var start) ||
                        !uint.TryParse(bounds[1], System.Globalization.NumberStyles.HexNumber, null, out var end) || start > end)
                        throw new InvalidDataException("无效的 IPv4 分流范围。");
                    data.V4Direct.Add((start, end));
                    continue;
                }
                if (parts[0] == "G6")
                {
                    if (!UInt128.TryParse(bounds[0], System.Globalization.NumberStyles.HexNumber, null, out var start) ||
                        !UInt128.TryParse(bounds[1], System.Globalization.NumberStyles.HexNumber, null, out var end) || start > end)
                        throw new InvalidDataException("无效的 IPv6 分流范围。");
                    data.V6Direct.Add((start, end));
                    continue;
                }
            }
            throw new InvalidDataException("内置分流规则包含无法识别的条目。");
        }
        return new RouteDatabase(data);
    }

    private sealed class RouteData
    {
        public List<string> ProxyExact { get; } = [];
        public List<string> ProxySuffix { get; } = [];
        public List<string> ProxyKeywords { get; } = [];
        public List<string> ProxyRegex { get; } = [];
        public List<string> DirectExact { get; } = [];
        public List<string> DirectSuffix { get; } = [];
        public List<string> DirectKeywords { get; } = [];
        public List<string> DirectRegex { get; } = [];
        public List<(uint Start, uint End)> V4Direct { get; } = [];
        public List<(UInt128 Start, UInt128 End)> V6Direct { get; } = [];
    }
}
