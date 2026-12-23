using TsubasaDesk.Core.Models;
using TsubasaDesk.Core.Security;

namespace TsubasaDesk.Tests;

internal static class TestProfiles
{
    public static TunnelProfile Valid(string name = "东京 · 主节点", string secret = "unit-test-secret-not-real") => new()
    {
        Id = "11111111-2222-4333-8444-555555555555",
        Name = name,
        Servers = ["edge.example:15300", "[2001:db8::10]:15301"],
        Password = secret,
        Fec = true,
        FecGen = 24,
        FecMin = 3,
        FecTarget = 0.0025,
        Harq = false,
        Paths = 6,
        Obfs = true,
        ObfsPrefix = "tls",
        Transport = "udp",
        WireMtu = 1400,
        TunMtu = 1320,
        TunAddr = "10.9.7.2/24",
        TunAddr6 = "fd09:7::2/64",
        Dns = ["1.1.1.1", "8.8.8.8"],
        BlockIPv6 = true,
        Calibrate = false,
        Pmtu = false,
        Reorder = false,
        KeepaliveSeconds = 21,
        HopSeconds = 45
    };
}

/// <summary>Reversible, non-interactive stand-in for DPAPI in storage unit tests.</summary>
internal sealed class FakeProtector : ISecretProtector
{
    public Exception? FailOnProtect { get; set; }
    public int ProtectCalls { get; private set; }

    public byte[] Protect(byte[] plaintext)
    {
        ProtectCalls++;
        if (FailOnProtect is not null) throw FailOnProtect;
        var output = new byte[plaintext.Length + 4];
        "FAKE"u8.CopyTo(output);
        for (var i = 0; i < plaintext.Length; i++) output[i + 4] = (byte)(plaintext[i] ^ 0xA5);
        return output;
    }

    public byte[] Unprotect(byte[] ciphertext)
    {
        if (ciphertext.Length < 4 || !ciphertext.AsSpan(0, 4).SequenceEqual("FAKE"u8))
            throw new InvalidDataException("test ciphertext marker missing");
        var output = new byte[ciphertext.Length - 4];
        for (var i = 0; i < output.Length; i++) output[i] = (byte)(ciphertext[i + 4] ^ 0xA5);
        return output;
    }
}

internal sealed class TemporaryDirectory : IDisposable
{
    public string Path { get; }

    public TemporaryDirectory(string prefix = "tsubasa-tests")
    {
        Path = System.IO.Path.Combine(AppContext.BaseDirectory, "test-data", prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); } catch { }
    }
}
