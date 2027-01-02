using TsubasaDesk.Core.Updates;
using TsubasaDesk.Core.Models;

namespace TsubasaDesk.Core.Engine;

/// <summary>
/// Version-dependent details of the bundled Yamabiko CLI. The desktop client
/// still drives the official executable; these rules only keep generated
/// configurations compatible with both the bundled release and a rollback.
/// </summary>
public static class EngineCompatibility
{
    public const string BundledVersion = "314.75";
    private const string PrefixRemovedVersion = "313.05";

    /// <summary>
    /// Yamabiko 313.05 chooses the wire obfuscation prefix itself and warns
    /// when an old configuration still carries [obfs].prefix. Older cores in
    /// the rollback directory still need the explicit setting.
    /// </summary>
    public static bool ShouldWriteObfsPrefix(EngineVersion? version)
    {
        if (version is null) return false;
        return EngineVersion.TryParse(PrefixRemovedVersion, out var removedAt)
            && removedAt is not null && version < removedAt;
    }

    /// <summary>True when a connection needs the elevated engine host.</summary>
    public static bool RequiresElevation(EngineConnectionMode mode, TunnelProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var transport = TunnelProfile.NormalizeTransport(profile.Transport);
        return mode == EngineConnectionMode.Tun || transport is "faketcp" or "faketcp-auto";
    }

    public static bool RequiresWinDivert(TunnelProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return TunnelProfile.NormalizeTransport(profile.Transport) is "faketcp" or "faketcp-auto";
    }

    /// <summary>
    /// A non-blocking notice for a server older than the selected client core.
    /// Protocol compatibility still permits the connection; only the newest
    /// performance improvements need both ends upgraded.
    /// </summary>
    public static string? ServerCoreNotice(string? serverCore, string? localCore)
    {
        if (string.IsNullOrWhiteSpace(serverCore)) return null;
        if (!EngineVersion.TryParse(serverCore, out var server) || server is null) return null;
        var localText = string.IsNullOrWhiteSpace(localCore) ? BundledVersion : localCore;
        if (!EngineVersion.TryParse(localText, out var local) || local is null) return null;
        if (server >= local) return null;
        return $"服务端核心 {server.Canonical} 低于本地 {local.Canonical}；仍可连接，最新性能改进需要服务端同步升级。";
    }
}
