using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaDesk.Core.Routing;

public enum ProfileRoutingMode
{
    /// <summary>Built-in mainland whitelist plus optional custom rules.</summary>
    Rule,
    /// <summary>All proxied traffic leaves through the remote tunnel exit.</summary>
    Global,
    /// <summary>All local-proxy traffic is connected directly without entering the tunnel.</summary>
    Direct
}

public enum RoutingRuleKind
{
    DomainSuffix,
    ExactDomain,
    Keyword,
    IpNetwork
}

public sealed record RoutingRule(
    string Id,
    RouteAction Action,
    RoutingRuleKind Kind,
    string Pattern,
    IPAddress? Network = null,
    int PrefixLength = 0)
{
    public string Display => $"{Action.ToString().ToLowerInvariant()} {KindPrefix}{Pattern}";
    public string KindPrefix => Kind switch
    {
        RoutingRuleKind.DomainSuffix => "domain:",
        RoutingRuleKind.ExactDomain => "exact:",
        RoutingRuleKind.Keyword => "keyword:",
        _ => "ip:"
    };
}

public sealed record RoutingRuleParseResult(RoutingRuleSet Rules, IReadOnlyList<string> Errors);

/// <summary>
/// Ordered custom routing rules. The first matching rule wins; unmatched
/// traffic then falls back to the built-in mainland whitelist. Rule text is a
/// simple line format suitable for editing/import/export:
/// <c>direct domain:example.com</c>, <c>proxy keyword:ads</c>,
/// <c>direct 10.0.0.0/8</c> or <c>proxy exact:api.example.com</c>.
/// </summary>
public sealed class RoutingRuleSet
{
    public const int MaxRules = 2000;
    public static RoutingRuleSet Empty { get; } = new([]);

    private readonly RoutingRule[] _rules;
    private RoutingRuleSet(IEnumerable<RoutingRule> rules) => _rules = rules.ToArray();
    public IReadOnlyList<RoutingRule> Rules => _rules;

    public bool TryMatch(string? host, out RouteAction action, out string ruleId)
    {
        action = RouteAction.Proxy;
        ruleId = "";
        var normalized = Normalize(host);
        if (normalized.Length == 0 || _rules.Length == 0) return false;
        var isAddress = IPAddress.TryParse(normalized, out var address);
        foreach (var rule in _rules)
        {
            var matched = rule.Kind switch
            {
                RoutingRuleKind.IpNetwork => isAddress && rule.Network is not null && AddressInNetwork(address!, rule.Network, rule.PrefixLength),
                RoutingRuleKind.DomainSuffix => !isAddress && DomainMatches(normalized, rule.Pattern),
                RoutingRuleKind.ExactDomain => !isAddress && normalized.Equals(rule.Pattern, StringComparison.OrdinalIgnoreCase),
                RoutingRuleKind.Keyword => normalized.Contains(rule.Pattern, StringComparison.OrdinalIgnoreCase),
                _ => false
            };
            if (!matched) continue;
            action = rule.Action;
            ruleId = rule.Id;
            return true;
        }
        return false;
    }

    public string ToText()
    {
        if (_rules.Length == 0) return "";
        var sb = new StringBuilder();
        foreach (var rule in _rules)
        {
            sb.Append(rule.Action == RouteAction.Direct ? "direct " : "proxy ");
            if (rule.Kind == RoutingRuleKind.IpNetwork) sb.Append(rule.Pattern);
            else sb.Append(rule.KindPrefix).Append(rule.Pattern);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public static RoutingRuleParseResult Parse(string? text)
    {
        var rules = new List<RoutingRule>();
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return new RoutingRuleParseResult(new RoutingRuleSet(rules), errors);
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal)) continue;
            if (rules.Count >= MaxRules)
            {
                errors.Add($"规则数量超过 {MaxRules} 条上限，后续行已忽略。");
                break;
            }
            var space = line.IndexOfAny([' ', '\t']);
            if (space <= 0)
            {
                errors.Add($"第 {i + 1} 行：应为「direct|proxy 规则」格式。");
                continue;
            }
            var actionText = line[..space].Trim().ToLowerInvariant();
            var spec = line[(space + 1)..].Trim();
            if (actionText is not ("direct" or "proxy"))
            {
                errors.Add($"第 {i + 1} 行：动作只能是 direct 或 proxy。");
                continue;
            }
            if (spec.Length == 0 || spec.Any(char.IsWhiteSpace) || spec.Any(char.IsControl) || spec.Length > 253)
            {
                errors.Add($"第 {i + 1} 行：规则内容为空、含空白或过长。");
                continue;
            }
            var action = actionText == "direct" ? RouteAction.Direct : RouteAction.Proxy;
            RoutingRuleKind kind;
            var pattern = spec.ToLowerInvariant();
            if (pattern.StartsWith("keyword:", StringComparison.Ordinal))
            {
                kind = RoutingRuleKind.Keyword;
                pattern = pattern["keyword:".Length..];
                if (pattern.Length is 0 or > 128)
                {
                    errors.Add($"第 {i + 1} 行：keyword 内容长度必须在 1–128 之间。");
                    continue;
                }
            }
            else if (pattern.StartsWith("domain:", StringComparison.Ordinal) || pattern.StartsWith("exact:", StringComparison.Ordinal))
            {
                kind = pattern.StartsWith("exact:", StringComparison.Ordinal) ? RoutingRuleKind.ExactDomain : RoutingRuleKind.DomainSuffix;
                var prefixLength = kind == RoutingRuleKind.ExactDomain ? "exact:".Length : "domain:".Length;
                pattern = pattern[prefixLength..].TrimEnd('.').TrimStart('.');
                if (pattern.Length == 0 || pattern.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '.' or '_')) || pattern.Contains("..", StringComparison.Ordinal))
                {
                    errors.Add($"第 {i + 1} 行：域名格式无效。");
                    continue;
                }
            }
            else if (pattern.StartsWith("ip:", StringComparison.Ordinal))
            {
                pattern = pattern["ip:".Length..];
                kind = RoutingRuleKind.IpNetwork;
            }
            else if (IPAddress.TryParse(pattern, out _) || pattern.Contains('/'))
            {
                kind = RoutingRuleKind.IpNetwork;
            }
            else
            {
                kind = RoutingRuleKind.DomainSuffix;
                pattern = pattern.TrimStart('.').TrimEnd('.');
                if (pattern.Length == 0 || pattern.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '.' or '_')) || pattern.Contains("..", StringComparison.Ordinal))
                {
                    errors.Add($"第 {i + 1} 行：域名格式无效（IP/CIDR 或 keyword:/exact:/domain: 前缀之外按域名后缀处理）。");
                    continue;
                }
            }
            if (kind == RoutingRuleKind.IpNetwork)
            {
                if (!TryParseNetwork(pattern, out var network, out var prefixBits))
                {
                    errors.Add($"第 {i + 1} 行：IP/CIDR 格式无效。");
                    continue;
                }
                pattern = $"{network}/{prefixBits}";
                rules.Add(new RoutingRule($"r{rules.Count}", action, kind, pattern, network, prefixBits));
            }
            else
            {
                rules.Add(new RoutingRule($"r{rules.Count}", action, kind, pattern));
            }
        }
        return new RoutingRuleParseResult(new RoutingRuleSet(rules), errors);
    }

    private static bool TryParseNetwork(string text, out IPAddress network, out int prefixBits)
    {
        network = IPAddress.None;
        prefixBits = 0;
        var slash = text.IndexOf('/');
        var addressText = slash < 0 ? text : text[..slash];
        if (!IPAddress.TryParse(addressText, out var parsed)) return false;
        if (parsed.IsIPv4MappedToIPv6) parsed = parsed.MapToIPv4();
        var maxBits = parsed.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (slash >= 0)
        {
            if (!int.TryParse(text[(slash + 1)..], out prefixBits) || prefixBits < 0 || prefixBits > maxBits) return false;
        }
        else prefixBits = maxBits;
        var bytes = parsed.GetAddressBytes();
        var masked = new byte[bytes.Length];
        for (var i = 0; i < bytes.Length; i++)
        {
            var remaining = prefixBits - i * 8;
            masked[i] = remaining >= 8 ? bytes[i]
                : remaining <= 0 ? (byte)0
                : (byte)(bytes[i] & (0xFF << (8 - remaining)));
        }
        network = new IPAddress(masked);
        return true;
    }

    private static bool AddressInNetwork(IPAddress address, IPAddress network, int prefixBits)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (network.IsIPv4MappedToIPv6) network = network.MapToIPv4();
        if (address.AddressFamily != network.AddressFamily) return false;
        var a = address.GetAddressBytes();
        var b = network.GetAddressBytes();
        var fullBytes = prefixBits / 8;
        for (var i = 0; i < fullBytes; i++)
            if (a[i] != b[i]) return false;
        var remaining = prefixBits % 8;
        if (remaining == 0) return true;
        var mask = (byte)(0xFF << (8 - remaining));
        return (a[fullBytes] & mask) == (b[fullBytes] & mask);
    }

    private static string Normalize(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "";
        var value = host.Trim();
        if (value.StartsWith('[') && value.EndsWith(']')) value = value[1..^1];
        return value.TrimEnd('.').ToLowerInvariant();
    }

    private static bool DomainMatches(string host, string pattern) =>
        host.Equals(pattern, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + pattern, StringComparison.OrdinalIgnoreCase);
}

public sealed class RoutingRuleStore
{
    public string FilePath { get; }
    public RoutingRuleStore(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) throw new ArgumentException("Data directory is required.", nameof(dataDirectory));
        FilePath = Path.Combine(dataDirectory, "routing-rules.txt");
    }

    public RoutingRuleParseResult Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new RoutingRuleParseResult(RoutingRuleSet.Empty, []);
            return RoutingRuleSet.Parse(File.ReadAllText(FilePath, Encoding.UTF8));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new RoutingRuleParseResult(RoutingRuleSet.Empty, [$"读取自定义规则失败：{ex.Message}"]);
        }
    }

    public void Save(RoutingRuleSet rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".tmp";
        try
        {
            File.WriteAllText(temp, rules.ToText(), new UTF8Encoding(false));
            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }
}
