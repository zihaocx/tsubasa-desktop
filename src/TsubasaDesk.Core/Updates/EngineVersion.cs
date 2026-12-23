using System.Globalization;

namespace TsubasaDesk.Core.Updates;

/// <summary>
/// A numeric Yamabiko release version such as 310.34 or 0.5.0. Only canonical,
/// path-safe versions are accepted so a release tag can never become a path.
/// </summary>
public sealed class EngineVersion : IComparable<EngineVersion>, IEquatable<EngineVersion>
{
    private const int MaxParts = 4;
    private const int MaxPartLength = 6;
    private readonly int[] _parts;

    private EngineVersion(int[] parts) => _parts = parts;

    public int PartCount => _parts.Length;
    public string Canonical => string.Join('.', _parts.Select(p => p.ToString(CultureInfo.InvariantCulture)));

    public static bool TryParse(string? value, out EngineVersion? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        if (text.Length > 1 && (text[0] == 'v' || text[0] == 'V')) text = text[1..];
        if (text.Length == 0) return false;
        var tokens = text.Split('.');
        if (tokens.Length is < 2 or > MaxParts) return false;
        var parts = new int[tokens.Length];
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Length is 0 or > MaxPartLength || token.Any(c => c is < '0' or > '9')) return false;
            // Keep the canonical form free of leading zeros (and Windows alternate data stream syntax).
            if (token.Length > 1 && token[0] == '0') return false;
            if (!int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out parts[i])) return false;
        }
        version = new EngineVersion(parts);
        return true;
    }

    /// <summary>Parses the output of <c>yamabiko.exe -version</c>.</summary>
    public static bool TryParseProcessOutput(string? output, out EngineVersion? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(output)) return false;
        var tokens = output.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return false;
        if (tokens[0].Equals("yamabiko", StringComparison.OrdinalIgnoreCase))
        {
            if (tokens.Length < 2) return false;
            return TryParse(tokens[1].Trim('(', ')', ','), out version);
        }
        return TryParse(tokens[0], out version);
    }

    public int CompareTo(EngineVersion? other)
    {
        if (other is null) return 1;
        var length = Math.Max(_parts.Length, other._parts.Length);
        for (var i = 0; i < length; i++)
        {
            var left = i < _parts.Length ? _parts[i] : 0;
            var right = i < other._parts.Length ? other._parts[i] : 0;
            var comparison = left.CompareTo(right);
            if (comparison != 0) return comparison;
        }
        return 0;
    }

    public bool Equals(EngineVersion? other) => other is not null && CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is EngineVersion other && Equals(other);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        var last = _parts.Length - 1;
        while (last > 0 && _parts[last] == 0) last--;
        for (var i = 0; i <= last; i++) hash.Add(_parts[i]);
        return hash.ToHashCode();
    }
    public override string ToString() => Canonical;
    public static bool operator >(EngineVersion left, EngineVersion right) => left.CompareTo(right) > 0;
    public static bool operator <(EngineVersion left, EngineVersion right) => left.CompareTo(right) < 0;
    public static bool operator >=(EngineVersion left, EngineVersion right) => left.CompareTo(right) >= 0;
    public static bool operator <=(EngineVersion left, EngineVersion right) => left.CompareTo(right) <= 0;
}
