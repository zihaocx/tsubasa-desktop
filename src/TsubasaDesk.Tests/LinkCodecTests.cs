using System.Text;
using System.Text.Json;
using TsubasaDesk.Core.Models;
using TsubasaDesk.Core.Networking;

namespace TsubasaDesk.Tests;

public sealed class LinkCodecTests
{
    [Fact]
    public void Encode_then_decode_preserves_every_profile_field()
    {
        var original = TestProfiles.Valid();
        original.ServerCore = "312.25";
        original.ServerPorts = 8;

        var link = LinkCodec.Encode(original);
        var decoded = LinkCodec.Decode(link);

        Assert.StartsWith(LinkCodec.ImportPrefix, link, StringComparison.Ordinal);
        Assert.Equal(original.Id, decoded.Id);
        Assert.Equal(original.Name, decoded.Name);
        Assert.Equal(original.Servers, decoded.Servers);
        Assert.Equal(original.Password, decoded.Password);
        Assert.Equal(original.Fec, decoded.Fec);
        Assert.Equal(original.FecGen, decoded.FecGen);
        Assert.Equal(original.FecMin, decoded.FecMin);
        Assert.Equal(original.FecTarget, decoded.FecTarget);
        Assert.Equal(original.Harq, decoded.Harq);
        Assert.Equal(original.Paths, decoded.Paths);
        Assert.Equal(original.Obfs, decoded.Obfs);
        Assert.Equal(original.ObfsPrefix, decoded.ObfsPrefix);
        Assert.Equal(original.Transport, decoded.Transport);
        Assert.Equal(original.Look, decoded.Look);
        Assert.Equal(original.Sni, decoded.Sni);
        Assert.Equal(original.ServerCore, decoded.ServerCore);
        Assert.Equal(original.ServerPorts, decoded.ServerPorts);
        Assert.Equal(original.WireMtu, decoded.WireMtu);
        Assert.Equal(original.TunMtu, decoded.TunMtu);
        Assert.Equal(original.TunAddr, decoded.TunAddr);
        Assert.Equal(original.TunAddr6, decoded.TunAddr6);
        Assert.Equal(original.Dns, decoded.Dns);
        Assert.Equal(original.BlockIPv6, decoded.BlockIPv6);
        Assert.Equal(original.Calibrate, decoded.Calibrate);
        Assert.Equal(original.Pmtu, decoded.Pmtu);
        Assert.Equal(original.Reorder, decoded.Reorder);
        Assert.Equal(original.KeepaliveSeconds, decoded.KeepaliveSeconds);
        Assert.Equal(original.HopSeconds, decoded.HopSeconds);
    }

    [Fact]
    public void Shared_link_wrapped_over_multiple_lines_is_accepted()
    {
        var link = LinkCodec.Encode(TestProfiles.Valid());
        var wrapped = "  " + link[..35] + "\r\n\t" + link[35..89] + "\n " + link[89..] + "\r\n";

        Assert.Equal(TestProfiles.Valid().Password, LinkCodec.Decode(wrapped).Password);
    }

    [Fact]
    public void Legacy_tcp_payload_without_look_is_read_as_udp()
    {
        var original = TestProfiles.Valid();
        original.Transport = "tcp";
        original.Look = "";
        original.Sni = "stream.example.net";
        original.Obfs = true;
        original.ObfsPrefix = "tls";

        var decoded = LinkCodec.Decode(LinkCodec.Encode(original));

        Assert.Equal("udp", decoded.Transport);
        Assert.Equal("", decoded.Look);
        Assert.Equal("stream.example.net", decoded.Sni);
        Assert.True(decoded.Obfs);
        Assert.Equal("tls", decoded.ObfsPrefix);
        Assert.Equal("UDP", decoded.TransportBadge);
    }

    [Fact]
    public void Legacy_private_payload_tcp_tls_look_is_upgraded_to_quic()
    {
        var payload = Payload("""
            {"name":"Legacy TLS look","password":"p","servers":["example.com:443"],"transport":"tcp","look":"tls","sni":"www.example.org","obfs":false,"obfsPrefix":"none"}
            """);

        var decoded = LinkCodec.Decode(LinkCodec.ImportPrefix + payload);

        Assert.Equal("udp", decoded.Transport);
        Assert.Equal("quic", decoded.Look);
        Assert.Equal("www.example.org", decoded.Sni);
        Assert.False(decoded.Obfs);
        Assert.Empty(LinkCodec.Validate(decoded));
    }

    [Fact]
    public void Official_quic_link_maps_camouflage_and_client_address()
    {
        var profile = LinkCodec.Decode(
            "tsubasa://p%40ss%20w%2Fsym@203.0.113.10:443?ip=10.9.0.2%2F24&look=quic&sni=www.example.org#TK%20%C2%B7%20QUIC");

        Assert.Equal("TK · QUIC", profile.Name);
        Assert.Equal(["203.0.113.10:443"], profile.Servers);
        Assert.Equal("p@ss w/sym", profile.Password);
        Assert.Equal("udp", profile.Transport);
        Assert.Equal("quic", profile.Look);
        Assert.Equal("www.example.org", profile.Sni);
        Assert.False(profile.Obfs);
        Assert.Equal("none", profile.ObfsPrefix);
        Assert.Equal("10.9.0.2/24", profile.TunAddr);
        Assert.Equal("UDP · QUIC", profile.TransportBadge);
        Assert.Contains("QUIC 伪装", profile.ObfsBadge);
        Assert.Equal("流量伪装", profile.ProtectionLabel);
        Assert.Equal("已开启 · QUIC", profile.ObfsStateText);
        Assert.False(string.IsNullOrWhiteSpace(profile.Id));
    }

    [Fact]
    public void Official_legacy_tcp_tls_look_is_upgraded_to_quic_on_udp()
    {
        var profile = LinkCodec.Decode(
            "tsubasa://s%3Ae%23c@[2001:db8::10]:8443?transport=tcp&look=tls&sni=cdn.example.org&ip=10.9.8.6%2F24#Edge+One");

        Assert.Equal("s:e#c", profile.Password);
        Assert.Equal(["[2001:db8::10]:8443"], profile.Servers);
        Assert.Equal("udp", profile.Transport);
        Assert.Equal("quic", profile.Look);
        Assert.Equal("cdn.example.org", profile.Sni);
        Assert.False(profile.Obfs);
        Assert.Equal("10.9.8.6/24", profile.TunAddr);
        Assert.Empty(LinkCodec.Validate(profile));
    }

    [Fact]
    public void Official_look_tls_is_rejected_until_fake_tcp_support_arrives()
    {
        var error = Assert.Throws<LinkFormatException>(() => LinkCodec.Decode(
            "tsubasa://s%3Ae%23c@[2001:db8::10]:8443?look=tls&sni=cdn.example.org&ip=10.9.8.6%2F24#Edge+One"));

        Assert.Contains("fake-TCP", error.Message);
        Assert.Contains("WinDivert", error.Message);
    }

    [Fact]
    public void Official_legacy_tcp_param_is_read_as_udp_and_obfuscation_keeps_its_mode()
    {
        var legacyTcp = LinkCodec.Decode("tsubasa://secret@example.net:443?transport=tcp&sni=stream.example.net#TCP");
        var quicWithLegacyTcp = LinkCodec.Decode("tsubasa://secret@example.net:443?transport=tcp&look=quic&sni=www.example.org#TcpQuic");
        var obfs = LinkCodec.Decode("tsubasa://secret@example.net:15300?obfs=tls&sni=www.example.org#Obfs");
        var defaults = LinkCodec.Decode("tsubasa://secret@example.net:15300#Plain");

        Assert.Equal("udp", legacyTcp.Transport);
        Assert.Equal("", legacyTcp.Look);
        Assert.Equal("", legacyTcp.Sni);
        Assert.False(legacyTcp.Obfs);
        Assert.Equal("udp", quicWithLegacyTcp.Transport);
        Assert.Equal("quic", quicWithLegacyTcp.Look);
        Assert.Equal("www.example.org", quicWithLegacyTcp.Sni);
        Assert.Equal("udp", obfs.Transport);
        Assert.Equal("", obfs.Look);
        Assert.True(obfs.Obfs);
        Assert.Equal("tls", obfs.ObfsPrefix);
        Assert.Equal("TLS 混淆", obfs.ProtectionLabel);
        Assert.Equal("已开启 · TLS", obfs.ObfsStateText);
        Assert.Equal("udp", defaults.Transport);
        Assert.Equal("", defaults.Look);
        Assert.Equal("", defaults.Sni);
        Assert.Equal("10.9.0.2/24", defaults.TunAddr);
    }

    [Fact]
    public void Official_wrapped_link_and_csv_ipv4_ipv6_address_list_import_cleanly()
    {
        var link = "tsubasa://secret@203.0.113.10:443?ip=10.9.0.2%2F24%2Cfd09%3A%3A2%2F64&look=quic&sni=www.example.org#Wrapped";
        var wrapped = link[..30] + "\r\n" + link[30..70] + "\n " + link[70..];

        var profile = LinkCodec.Decode(wrapped);

        Assert.Equal("Wrapped", profile.Name);
        Assert.Equal("10.9.0.2/24", profile.TunAddr);
        Assert.Equal("quic", profile.Look);
    }

    [Theory]
    [InlineData("tsubasa://pw@203.0.113.10:443?transport=faketcp&look=tls&sni=www.example.org#X", "WinDivert")]
    [InlineData("tsubasa://pw@203.0.113.10:443?transport=faketcp-auto&look=quic&sni=www.example.org#X", "WinDivert")]
    [InlineData("tsubasa://pw@203.0.113.10:443?look=quic&sni=www.example.org&via=relay.example:443#X", "中继")]
    [InlineData("tsubasa://pw@203.0.113.10:443?look=tls&sni=www.example.org#X", "fake-TCP")]
    [InlineData("tsubasa://pw@203.0.113.10:443?transport=udp&look=tls&sni=www.example.org#X", "WinDivert")]
    [InlineData("tsubasa://pw@203.0.113.10:443?transport=auto#X", "transport")]
    [InlineData("tsubasa://pw@203.0.113.10:15300?look=quic&obfs=tls&sni=www.example.org#X", "不能同时启用")]
    [InlineData("tsubasa://pw@203.0.113.10:443?look=quic#X", "必须提供服务器名称")]
    [InlineData("tsubasa://pw@203.0.113.10:443?look=ftp&sni=www.example.org#X", "look")]
    [InlineData("tsubasa://pw@203.0.113.10:443?transport=ftp#X", "transport")]
    [InlineData("tsubasa://pw@203.0.113.10:443?obfs=http#X", "obfs")]
    [InlineData("tsubasa://pw@203.0.113.10:443?also=other.example#X", "also")]
    [InlineData("tsubasa://pw@203.0.113.10:443?also=192.0.2.1%2C#X", "also")]
    [InlineData("tsubasa://pw@203.0.113.10:443?also=192.0.2.1%3A0#X", "also")]
    [InlineData("tsubasa://pw@203.0.113.10:443?ip=10.9.0.0%2F24&look=quic&sni=www.example.org#X", "网络或广播")]
    [InlineData("tsubasa://pw@203.0.113.10:443?ip=10.9.0.255%2F24&look=quic&sni=www.example.org#X", "网络或广播")]
    [InlineData("tsubasa://pw@203.0.113.10:443?ip=fd09%3A%3A2%2F64&look=quic&sni=www.example.org#X", "IPv6")]
    [InlineData("tsubasa://pw@203.0.113.10:443?ip=not-a-cidr&look=quic&sni=www.example.org#X", "IPv4 CIDR")]
    [InlineData("tsubasa://pw@203.0.113.10:443?look=quic&sni=bad%ZZ#X", "转义")]
    [InlineData("tsubasa://pw@203.0.113.10?look=quic&sni=www.example.org#X", "端口")]
    public void Official_link_rejects_unsupported_or_invalid_settings_with_actionable_errors(string link, string expected)
    {
        var error = Assert.Throws<LinkFormatException>(() => LinkCodec.Decode(link));

        Assert.Contains(expected, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Android_one_click_json_link_imports_look_name_server_core_and_port_group()
    {
        var payload = Payload("""
            {"v":1,"name":"Tokyo QUIC","password":"p","servers":["203.0.113.10:443"],"transport":"udp","obfs":false,"obfsPrefix":"none","paths":4,"look":"quic","lookName":"www.example.org","serverCore":"312.25","serverPorts":8}
            """);

        var profile = LinkCodec.Decode("tsubasa://import/v1/" + payload);

        Assert.Equal("Tokyo QUIC", profile.Name);
        Assert.Equal("udp", profile.Transport);
        Assert.Equal("quic", profile.Look);
        Assert.Equal("www.example.org", profile.Sni);
        Assert.False(profile.Obfs);
        Assert.Equal("312.25", profile.ServerCore);
        Assert.Equal(8, profile.ServerPorts);
        Assert.Contains("服务端核心 312.25", profile.ServerCoreText);
        Assert.Equal("UDP · QUIC", profile.TransportBadge);
        Assert.Empty(LinkCodec.Validate(profile));
    }

    [Fact]
    public void Legacy_json_sni_wins_over_look_name_when_both_are_present()
    {
        var payload = Payload("""
            {"password":"p","servers":["example.com:443"],"look":"quic","sni":"sni.example.org","lookName":"look.example.org"}
            """);

        var profile = LinkCodec.Decode("tsubasa://import/v1/" + payload);

        Assert.Equal("sni.example.org", profile.Sni);
    }

    [Fact]
    public void Official_also_link_remains_importable_through_its_primary_address()
    {
        var also = Uri.EscapeDataString("2001:db8::7,198.51.100.4:15320,[2001:db8::9]:443");
        var profile = LinkCodec.Decode(
            "tsubasa://pw@192.0.2.7:15300?also=" + also + "&look=quic&sni=www.example.org#Home");

        // Yamabiko 312.25 SOCKS mode cannot attach extra paths to a node; the
        // primary address still connects and the extras are validated, not
        // silently stored as separate selectable exits.
        Assert.Equal(["192.0.2.7:15300"], profile.Servers);
        Assert.Equal("quic", profile.Look);
        Assert.Equal("www.example.org", profile.Sni);
        Assert.Empty(LinkCodec.Validate(profile));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(65)]
    public void Validation_rejects_server_ports_outside_the_supported_range(int ports)
    {
        var profile = TestProfiles.Valid();
        profile.ServerPorts = ports;

        Assert.Contains(LinkCodec.Validate(profile), e => e.Contains("serverPorts"));
    }

    [Fact]
    public void Validation_rejects_malformed_server_core_metadata()
    {
        var profile = TestProfiles.Valid();
        profile.ServerCore = new string('9', 65);
        Assert.Contains(LinkCodec.Validate(profile), e => e.Contains("serverCore"));

        profile.ServerCore = "312.25\ninjected";
        Assert.Contains(LinkCodec.Validate(profile), e => e.Contains("serverCore"));
    }

    [Fact]
    public void Minimal_v1_payload_receives_documented_defaults()
    {
        var payload = Payload("""{"v":1,"password":"secret","servers":["example.com:15300"]}""");

        var profile = LinkCodec.Decode("tsubasa://import/v1/" + payload);

        Assert.False(string.IsNullOrWhiteSpace(profile.Id));
        Assert.Equal("Tsubasa", profile.Name);
        Assert.Equal(["example.com:15300"], profile.Servers);
        Assert.Equal(16, profile.FecGen);
        Assert.Equal(0, profile.FecMin);
        Assert.Equal(0.001, profile.FecTarget);
        Assert.Equal(4, profile.Paths);
        Assert.True(profile.Fec);
        Assert.True(profile.Harq);
        Assert.False(profile.Obfs);
        Assert.Equal("none", profile.ObfsPrefix);
        Assert.Equal(["1.1.1.1"], profile.Dns);
        Assert.Equal(1452, profile.WireMtu);
        Assert.Equal(1380, profile.TunMtu);
        Assert.Equal(15, profile.KeepaliveSeconds);
        Assert.Equal(0, profile.HopSeconds);
    }

    [Fact]
    public void Android_client_payload_with_none_prefix_keeps_it()
    {
        var payload = Payload("""{"v":"1","name":"Tokyo","password":"p","servers":["203.0.113.4:15300"],"obfs":true,"obfsPrefix":"none","fec":false,"paths":2}""");

        var profile = LinkCodec.Decode("tsubasa://import/v1/" + payload);

        Assert.True(profile.Obfs);
        Assert.Equal("none", profile.ObfsPrefix);
        Assert.False(profile.Fec);
        Assert.Equal(2, profile.Paths);
    }

    [Fact]
    public void Raw_payload_and_query_payload_forms_are_supported()
    {
        var json = """{"name":"Backup","password":"p","servers":["backup.example:15300"]}""";
        var payload = Payload(json);
        var raw = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

        Assert.Equal("Backup", LinkCodec.Decode(payload).Name);
        Assert.Equal("Backup", LinkCodec.Decode(raw).Name);
        Assert.Equal("Backup", LinkCodec.Decode("tsubasa://import/?d=" + payload).Name);
        Assert.Equal("Backup", LinkCodec.Decode("TSUBASA://IMPORT/V1/" + payload).Name);
        Assert.Equal("Backup", LinkCodec.Decode("tsubasa://host/path?data=" + Uri.EscapeDataString(payload) + "&x=1").Name);
    }

    [Fact]
    public void Unknown_payload_fields_are_ignored_for_forward_compatibility()
    {
        var payload = Payload("""{"v":1,"name":"Future","password":"p","servers":["future.example:15300"],"newKnob":42}""");

        Assert.Equal("Future", LinkCodec.Decode("tsubasa://import/v1/" + payload).Name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n")]
    [InlineData("https://example.com/not-a-tsubasa-link")]
    [InlineData("tsubasa://import/v1/")]
    [InlineData("tsubasa://import/v2/abc")]
    public void Missing_or_foreign_links_produce_a_friendly_format_error(string? input)
    {
        var error = Assert.Throws<LinkFormatException>(() => LinkCodec.Decode(input));

        Assert.NotEmpty(error.Message);
        Assert.False(LinkCodec.TryDecode(input, out var profile, out var friendly));
        Assert.Null(profile);
        Assert.Equal(error.Message, friendly);
    }

    [Theory]
    [InlineData("A")] // base64url length 1 is impossible
    [InlineData("!!!!")]
    public void Malformed_base64_is_rejected(string payload)
    {
        Assert.Throws<LinkFormatException>(() => LinkCodec.Decode("tsubasa://import/v1/" + payload));
    }

    [Fact]
    public void Invalid_utf8_and_invalid_json_are_rejected()
    {
        var invalidUtf8 = Convert.ToBase64String([0xff, 0xfe, 0xfd]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Throws<LinkFormatException>(() => LinkCodec.Decode("tsubasa://import/v1/" + invalidUtf8));
        Assert.Throws<LinkFormatException>(() => LinkCodec.Decode("tsubasa://import/v1/" + Payload("not json")));
        Assert.Throws<LinkFormatException>(() => LinkCodec.Decode("tsubasa://import/v1/" + Payload("[]")));
    }

    [Fact]
    public void Unsupported_wire_version_is_rejected()
    {
        var payload = Payload("""{"v":2,"password":"p","servers":["example.com:15300"]}""");

        var error = Assert.Throws<LinkFormatException>(() => LinkCodec.Decode("tsubasa://import/v1/" + payload));
        Assert.Contains("协议版本", error.Message);
    }

    [Fact]
    public void Payload_missing_password_or_servers_is_explained()
    {
        var noPassword = Assert.Throws<LinkFormatException>(() => LinkCodec.Decode("tsubasa://import/v1/" + Payload("""{"servers":["example.com:15300"]}""")));
        Assert.Contains("密码", noPassword.Message);
        var noServers = Assert.Throws<LinkFormatException>(() => LinkCodec.Decode("tsubasa://import/v1/" + Payload("""{"password":"p"}""")));
        Assert.Contains("服务器地址", noServers.Message);
    }

    [Fact]
    public void Encode_refuses_an_invalid_profile()
    {
        var profile = TestProfiles.Valid();
        profile.Ports_InvalidateForTest();

        Assert.Throws<LinkFormatException>(() => LinkCodec.Encode(profile));
    }

    [Fact]
    public void Validation_accepts_documented_boundary_values()
    {
        var profile = TestProfiles.Valid();
        profile.Name = new string('名', LinkCodec.NameMaxLength);
        profile.FecGen = 255;
        profile.FecMin = 255;
        profile.FecTarget = 0;
        profile.Paths = 16;
        profile.WireMtu = LinkCodec.WireMtuMin;
        profile.TunMtu = LinkCodec.TunMtuMax;
        profile.KeepaliveSeconds = 3600;
        profile.HopSeconds = 86400;
        profile.Dns = ["1.1.1.1", "1.0.0.1", "8.8.8.8", "8.8.4.4"];
        Assert.Empty(LinkCodec.Validate(profile));

        profile.Name = "A";
        profile.FecGen = 0;
        profile.FecMin = 0;
        profile.Paths = 1;
        profile.WireMtu = LinkCodec.WireMtuMax;
        profile.TunMtu = LinkCodec.TunMtuMin;
        profile.KeepaliveSeconds = 1;
        profile.HopSeconds = 0;
        profile.Transport = "UDP";
        Assert.Empty(LinkCodec.Validate(profile));
    }

    [Fact]
    public void Validation_collects_multiple_actionable_problems()
    {
        var profile = TestProfiles.Valid();
        profile.Name = " ";
        profile.Password = "";
        profile.Servers = ["example.com", "host:0", "host:65536", "host:abc"];
        profile.Transport = "faketcp";
        profile.FecGen = 256;
        profile.FecMin = 3;
        profile.FecTarget = 1;
        profile.Paths = 17;
        profile.WireMtu = 575;
        profile.TunMtu = 9001;
        profile.TunAddr = "not-cidr";
        profile.ObfsPrefix = "http";
        profile.KeepaliveSeconds = 0;
        profile.HopSeconds = 86401;
        profile.Dns = ["1", "2", "3", "4", "5"];

        var errors = LinkCodec.Validate(profile);

        Assert.True(errors.Count >= 14, $"Expected each invalid area to be reported, got {errors.Count}.");
        Assert.Contains(errors, e => e.Contains("节点名称"));
        Assert.Contains(errors, e => e.Contains("节点密码"));
        Assert.Contains(errors, e => e.Contains("UDP"));
        Assert.Contains(errors, e => e.Contains("255"));
        Assert.Contains(errors, e => e.Contains("目标残损率"));
        Assert.Contains(errors, e => e.Contains("并发路径"));
        Assert.Contains(errors, e => e.Contains("线路 MTU"));
        Assert.Contains(errors, e => e.Contains("隧道 MTU"));
        Assert.Contains(errors, e => e.Contains("CIDR"));
        Assert.Contains(errors, e => e.Contains("混淆前缀"));
        Assert.Contains(errors, e => e.Contains("心跳"));
        Assert.Contains(errors, e => e.Contains("换路"));
        Assert.Contains(errors, e => e.Contains("DNS"));
    }

    [Fact]
    public void Fec_minimum_cannot_exceed_group_size()
    {
        var profile = TestProfiles.Valid();
        profile.FecGen = 16;
        profile.FecMin = 17;
        profile.FecTarget = double.NaN;

        var errors = LinkCodec.Validate(profile);

        Assert.Contains(errors, e => e.Contains("最小冗余"));
        Assert.Contains(errors, e => e.Contains("目标残损率"));
    }

    [Fact]
    public void Clone_deep_copies_mutable_collections_and_settings()
    {
        var original = TestProfiles.Valid();
        var clone = original.Clone();

        clone.Servers.Add("extra.example:1");
        clone.Dns.Clear();
        clone.Name = "Changed";
        clone.HopSeconds = 0;

        Assert.Equal(2, original.Servers.Count);
        Assert.Equal(2, original.Dns.Count);
        Assert.Equal("东京 · 主节点", original.Name);
        Assert.Equal(45, original.HopSeconds);
        Assert.NotEqual(original.Name, clone.Name);
    }

    [Theory]
    [InlineData("AWS KR", "KR")]
    [InlineData("SJC4837", "SJ")] // one token: first two letters, so the cloud prefix stays compact
    [InlineData("tokyo-edge", "TE")]
    [InlineData("东京 · 主节点", "东京")]
    [InlineData("  ", "TS")]
    public void Initials_are_stable_and_handle_mixed_names(string name, string expected)
    {
        Assert.Equal(expected, TestProfiles.Valid(name).Initials);
    }

    private static string Payload(string json) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

internal static class LinkCodecTestExtensions
{
    public static void Ports_InvalidateForTest(this TunnelProfile profile)
    {
        profile.Servers = ["example.com:not-a-port"];
    }
}
