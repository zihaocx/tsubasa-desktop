using System.Net;
using System.Text;
using TsubasaDesk.Core.Models;
using TsubasaDesk.Core.Routing;

namespace TsubasaDesk.Tests;

public sealed partial class RoutingTests
{
    [Fact]
    public void Custom_rule_set_parses_ordered_domain_keyword_and_cidr_rules_and_roundtrips()
    {
        var parsed = RoutingRuleSet.Parse("""
            # custom routes
            proxy domain:Example.com
            direct keyword:Ads
            proxy exact:api.test
            direct 10.1.2.3/8
            proxy 2001:db8::1
            // another comment
            """);

        Assert.Empty(parsed.Errors);
        Assert.Equal(5, parsed.Rules.Rules.Count);
        var rules = parsed.Rules;
        Assert.Equal(RoutingRuleKind.DomainSuffix, rules.Rules[0].Kind);
        Assert.Equal("example.com", rules.Rules[0].Pattern);
        Assert.Equal(RoutingRuleKind.Keyword, rules.Rules[1].Kind);
        Assert.Equal("ads", rules.Rules[1].Pattern);
        Assert.Equal(RoutingRuleKind.IpNetwork, rules.Rules[3].Kind);
        Assert.Equal("10.0.0.0/8", rules.Rules[3].Pattern);
        Assert.Equal("2001:db8::1/128", rules.Rules[4].Pattern);

        Assert.True(rules.TryMatch("www.example.com", out var action, out var id));
        Assert.Equal(RouteAction.Proxy, action);
        Assert.Equal("r0", id);
        Assert.False(rules.TryMatch("notexample.com", out _, out _));
        Assert.True(rules.TryMatch("my-ads-server.test", out action, out id));
        Assert.Equal(RouteAction.Direct, action);
        Assert.Equal("r1", id);
        Assert.True(rules.TryMatch("api.test", out action, out _));
        Assert.Equal(RouteAction.Proxy, action);
        Assert.False(rules.TryMatch("sub.api.test", out _, out _));
        Assert.True(rules.TryMatch("10.99.0.1", out action, out id));
        Assert.Equal(RouteAction.Direct, action);
        Assert.Equal("r3", id);
        Assert.False(rules.TryMatch("11.0.0.1", out _, out _));
        Assert.True(rules.TryMatch("2001:db8::1", out action, out _));
        Assert.Equal(RouteAction.Proxy, action);

        var reparsed = RoutingRuleSet.Parse(rules.ToText());
        Assert.Empty(reparsed.Errors);
        Assert.Equal(rules.Rules.Select(r => r.Display), reparsed.Rules.Rules.Select(r => r.Display));

        var ordered = RoutingRuleSet.Parse("direct keyword:example\nproxy domain:example.com");
        Assert.True(ordered.Rules.TryMatch("www.example.com", out action, out id));
        Assert.Equal(RouteAction.Direct, action);
        Assert.Equal("r0", id);
    }

    [Fact]
    public void Custom_rule_parser_reports_invalid_lines_without_crashing()
    {
        var parsed = RoutingRuleSet.Parse("""
            noaction example.com
            allow example.com
            direct
            direct domain:
            direct 10.0.0.0/99
            direct keyword:
            proxy exact:bad host
            direct good.example
            """);

        Assert.Single(parsed.Rules.Rules);
        Assert.Equal("good.example", parsed.Rules.Rules[0].Pattern);
        Assert.True(parsed.Errors.Count >= 7, string.Join("\n", parsed.Errors));
        Assert.Empty(RoutingRuleSet.Parse("  \n# only comment\n").Rules.Rules);
    }

    [Fact]
    public void Legacy_bypass_preference_maps_to_rule_or_global_and_explicit_mode_overrides_it()
    {
        var profile = TestProfiles.Valid();
        Assert.Null(profile.RoutingMode);
        Assert.Equal(ProfileRoutingMode.Rule, profile.EffectiveRoutingMode);
        profile.BypassMainland = false;
        Assert.Equal(ProfileRoutingMode.Global, profile.EffectiveRoutingMode);
        profile.RoutingMode = ProfileRoutingMode.Direct;
        Assert.Equal(ProfileRoutingMode.Direct, profile.EffectiveRoutingMode);
        Assert.Equal(ProfileRoutingMode.Direct, profile.Clone().EffectiveRoutingMode);
        profile.RoutingMode = ProfileRoutingMode.Rule;
        Assert.Equal(ProfileRoutingMode.Rule, profile.EffectiveRoutingMode);
    }

    [Fact]
    public void Routing_rule_store_saves_and_loads_plain_text_rules()
    {
        using var dir = new TemporaryDirectory("routing-rules");
        var store = new RoutingRuleStore(dir.Path);
        Assert.Empty(store.Load().Rules.Rules);
        var parsed = RoutingRuleSet.Parse("proxy domain:example.com\ndirect keyword:ads\n");
        store.Save(parsed.Rules);
        var loaded = store.Load();
        Assert.Empty(loaded.Errors);
        Assert.Equal(parsed.Rules.Rules.Select(r => r.Display), loaded.Rules.Rules.Select(r => r.Display));
        Assert.Equal(Path.Combine(dir.Path, "routing-rules.txt"), store.FilePath);
        Assert.DoesNotContain("password", File.ReadAllText(store.FilePath), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Smart_proxy_direct_mode_routes_everything_direct_and_counts_mode_hits()
    {
        await using var destination = new EchoServer();
        await using var router = new SmartProxyServer(0, 9, null, null, ProfileRoutingMode.Direct);
        await router.StartAsync();
        using var client = await ConnectAsync(router.ListenPort);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 0 });
        Assert.Equal(new byte[] { 5, 0 }, await ReadBytesAsync(stream, 2));
        await stream.WriteAsync(SocksRequest(IPAddress.Loopback, destination.Port));
        Assert.Equal(0, (await ReadBytesAsync(stream, 10))[1]);
        await AssertEchoAsync(stream, "direct mode payload");

        Assert.Equal(1, router.Stats.DirectConnections);
        Assert.Equal(0, router.Stats.ProxiedConnections);
        Assert.Equal(1, router.RuleHitCounts["mode:direct"]);
        Assert.Equal(ProfileRoutingMode.Direct, router.RoutingMode);
    }

    [Fact]
    public async Task Smart_proxy_custom_proxy_rule_overrides_builtin_direct_and_first_match_wins()
    {
        await using var upstream = new FakeSocks5EchoServer();
        var rules = RoutingRuleSet.Parse("proxy domain:baidu.com\ndirect keyword:baidu.com\n");
        await using var router = new SmartProxyServer(0, upstream.Port, null, null, ProfileRoutingMode.Rule, rules.Rules);
        await router.StartAsync();
        using var client = await ConnectAsync(router.ListenPort);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 0 });
        Assert.Equal(new byte[] { 5, 0 }, await ReadBytesAsync(stream, 2));
        await stream.WriteAsync(SocksDomainRequest("www.baidu.com", 443));
        Assert.Equal(0, (await ReadBytesAsync(stream, 10))[1]);
        await AssertEchoAsync(stream, "custom proxy payload");

        Assert.Equal((3, "www.baidu.com", 443), await upstream.NextRequest.Task.WaitAsync(Timeout));
        Assert.Equal(1, router.Stats.ProxiedConnections);
        Assert.Equal(0, router.Stats.DirectConnections);
        Assert.Equal(1, router.RuleHitCounts["custom:r0"]);
        Assert.False(router.RuleHitCounts.ContainsKey("custom:r1"));
        Assert.False(router.RuleHitCounts.ContainsKey("builtin:direct"));
        Assert.False(router.RuleHitCounts.ContainsKey("builtin:proxy"));
    }

    [Fact]
    public async Task Smart_proxy_custom_ip_rule_and_global_mode_hits_are_recorded()
    {
        await using var destination = new EchoServer();
        var directRules = RoutingRuleSet.Parse("direct 127.0.0.0/8\n");
        await using (var router = new SmartProxyServer(0, 9, null, null, ProfileRoutingMode.Rule, directRules.Rules))
        {
            await router.StartAsync();
            using var client = await ConnectAsync(router.ListenPort);
            var stream = client.GetStream();
            await stream.WriteAsync(new byte[] { 5, 1, 0 });
            await ReadBytesAsync(stream, 2);
            await stream.WriteAsync(SocksRequest(IPAddress.Loopback, destination.Port));
            Assert.Equal(0, (await ReadBytesAsync(stream, 10))[1]);
            await AssertEchoAsync(stream, "custom ip direct");
            Assert.Equal(1, router.Stats.DirectConnections);
            Assert.Equal(1, router.RuleHitCounts["custom:r0"]);
            Assert.False(router.RuleHitCounts.ContainsKey("builtin:direct"));
        }

        await using var upstream = new FakeSocks5EchoServer();
        var rules = RoutingRuleSet.Parse("direct exact:baidu.com");
        await using var globalRouter = new SmartProxyServer(0, upstream.Port, null, null, ProfileRoutingMode.Global, rules.Rules);
        await globalRouter.StartAsync();
        using var globalClient = await ConnectAsync(globalRouter.ListenPort);
        var globalStream = globalClient.GetStream();
        await globalStream.WriteAsync(new byte[] { 5, 1, 0 });
        await ReadBytesAsync(globalStream, 2);
        await globalStream.WriteAsync(SocksDomainRequest("baidu.com", 443));
        Assert.Equal(0, (await ReadBytesAsync(globalStream, 10))[1]);
        await AssertEchoAsync(globalStream, "global proxy payload");
        Assert.Equal(1, globalRouter.Stats.ProxiedConnections);
        Assert.Equal(1, globalRouter.RuleHitCounts["mode:global"]);
        Assert.False(globalRouter.RuleHitCounts.ContainsKey("custom:r0"));
    }
}
