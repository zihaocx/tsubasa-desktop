using TsubasaDesk.Core.Engine;
using TsubasaDesk.Core.Models;
using TsubasaDesk.Core.Updates;

namespace TsubasaDesk.Tests;

public sealed class EngineCompatibilityTests
{
    [Theory]
    [InlineData("310.34", true)]
    [InlineData("312.25", true)]
    [InlineData("313.05", false)]
    [InlineData("314.01", false)]
    public void Only_cores_before_313_still_receive_the_obfuscation_prefix(string version, bool expected)
    {
        Assert.True(EngineVersion.TryParse(version, out var parsed));
        Assert.Equal(expected, EngineCompatibility.ShouldWriteObfsPrefix(parsed));
    }

    [Fact]
    public void An_unknown_or_missing_core_version_uses_the_bundled_behavior()
    {
        Assert.False(EngineCompatibility.ShouldWriteObfsPrefix(null));
    }

    [Fact]
    public void Older_server_core_gets_a_non_blocking_upgrade_notice()
    {
        var notice = EngineCompatibility.ServerCoreNotice("312.25", "313.05");

        Assert.NotNull(notice);
        Assert.Contains("312.25", notice);
        Assert.Contains("313.05", notice);
        Assert.Contains("仍可连接", notice);
        Assert.Null(EngineCompatibility.ServerCoreNotice("313.05", "313.05"));
        Assert.Null(EngineCompatibility.ServerCoreNotice("314.01", "313.05"));
        Assert.Null(EngineCompatibility.ServerCoreNotice("", "313.05"));
        Assert.Null(EngineCompatibility.ServerCoreNotice("not-a-version", "313.05"));
    }

    [Fact]
    public void Missing_local_version_means_the_bundled_core()
    {
        var notice = EngineCompatibility.ServerCoreNotice("312.25", "");

        Assert.NotNull(notice);
        Assert.Contains("314.75", notice);
    }

    [Theory]
    [InlineData("udp", EngineConnectionMode.SystemProxy, false)]
    [InlineData("udp", EngineConnectionMode.Tun, true)]
    [InlineData("faketcp", EngineConnectionMode.SystemProxy, true)]
    [InlineData("faketcp-auto", EngineConnectionMode.SystemProxy, true)]
    [InlineData("tcp", EngineConnectionMode.SystemProxy, false)]
    public void Elevation_requirement_matches_transport_and_connection_mode(string transport,
        EngineConnectionMode mode, bool expected)
    {
        var profile = new TunnelProfile { Transport = transport };

        Assert.Equal(expected, EngineCompatibility.RequiresElevation(mode, profile));
    }
}
