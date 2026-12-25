using TsubasaDesk.Core.Diagnostics;
using TsubasaDesk.Core.Networking;

namespace TsubasaDesk.Tests;

public sealed partial class ProxyAndLogTests : IDisposable
{
    private readonly string _directory = Path.Combine(AppContext.BaseDirectory, "test-data", "proxy-log-" + Guid.NewGuid().ToString("N"));

    public ProxyAndLogTests() => Directory.CreateDirectory(_directory);
    public void Dispose() { try { Directory.Delete(_directory, recursive: true); } catch { } }

    private string BackupPath => Path.Combine(_directory, "system-proxy-backup.json");

    [Fact]
    public void Enable_then_disable_restores_exact_original_registry_values_and_deletes_backup()
    {
        var original = new SystemProxyRegistryState(
            new(true, "Dword", "1"),
            new(true, "String", "corp.proxy:8080"),
            new(true, "String", "*.corp.local;10.*"),
            new(true, "String", "http://wpad.corp/proxy.pac"));
        var backend = new FakeBackend(original);
        var manager = new SystemProxyManager(BackupPath, backend);

        Assert.True(manager.TryEnable("127.0.0.1:43127", out var enabled));

        Assert.True(manager.IsManaged);
        Assert.True(File.Exists(BackupPath));
        Assert.Equal("127.0.0.1:43127", backend.State.ProxyServer.Value);
        Assert.Equal("1", backend.State.ProxyEnable.Value);
        Assert.False(backend.State.AutoConfigUrl.Exists);
        Assert.StartsWith("*.corp.local;10.*;", backend.State.ProxyOverride.Value);
        Assert.Contains("<local>", backend.State.ProxyOverride.Value);
        Assert.Contains("127.*", backend.State.ProxyOverride.Value);
        Assert.Contains("192.168.*", backend.State.ProxyOverride.Value);
        Assert.Contains("43127", enabled);

        Assert.True(manager.TryDisable(out _));

        Assert.False(manager.IsManaged);
        Assert.False(File.Exists(BackupPath));
        Assert.Equal(original, backend.State);
    }

    [Fact]
    public void Missing_values_are_restored_as_missing_rather_than_written_as_defaults()
    {
        var original = new SystemProxyRegistryState(
            ProxyRegistryValue.Missing, ProxyRegistryValue.Missing, ProxyRegistryValue.Missing, ProxyRegistryValue.Missing);
        var backend = new FakeBackend(original);
        var manager = new SystemProxyManager(BackupPath, backend);

        Assert.True(manager.TryEnable("127.0.0.1:41000", out _));
        Assert.True(manager.TryDisable(out _));

        Assert.Equal(original, backend.State);
        Assert.False(manager.IsManaged);
    }

    [Fact]
    public void Pending_backup_from_a_dead_process_is_recovered_on_next_start()
    {
        var original = new SystemProxyRegistryState(
            new(true, "Dword", "0"), new(false, "", null), new(false, "", null), new(false, "", null));
        var backend = new FakeBackend(original);
        var crashed = new SystemProxyManager(BackupPath, backend);
        Assert.True(crashed.TryEnable("127.0.0.1:42000", out _));
        Assert.True(File.Exists(BackupPath));

        var restarted = new SystemProxyManager(BackupPath, backend);
        Assert.True(restarted.TryRecoverPending(out var message));

        Assert.Contains("已恢复", message);
        Assert.Equal(original, backend.State);
        Assert.False(File.Exists(BackupPath));
    }

    [Fact]
    public void Disable_never_overwrites_a_proxy_that_another_program_replaced()
    {
        var original = new SystemProxyRegistryState(
            new(true, "Dword", "0"), new(false, "", null), new(false, "", null), new(false, "", null));
        var backend = new FakeBackend(original);
        var manager = new SystemProxyManager(BackupPath, backend);
        Assert.True(manager.TryEnable("127.0.0.1:42001", out _));
        var replaced = backend.State with { ProxyEnable = new(true, "Dword", "0"), ProxyServer = new(true, "String", "other.proxy:3128") };
        backend.State = replaced;

        Assert.False(manager.TryDisable(out var message));

        Assert.False(manager.IsManaged);
        Assert.Equal(replaced, backend.State);
        Assert.False(File.Exists(BackupPath));
        Assert.Contains("其他程序", message);
    }

    [Fact]
    public void Failed_apply_rolls_back_partial_changes_and_keeps_local_tunnel_usable()
    {
        var original = new SystemProxyRegistryState(
            new(false, "", null), new(false, "", null), new(false, "", null), new(false, "", null));
        var backend = new FakeBackend(original) { ThrowAfterApply = true };
        var manager = new SystemProxyManager(BackupPath, backend);

        Assert.False(manager.TryEnable("127.0.0.1:42002", out var message));

        Assert.Equal(original, backend.State);
        Assert.Equal(1, backend.RestoreCount);
        Assert.False(manager.IsManaged);
        Assert.False(File.Exists(BackupPath));
        Assert.Contains("本地代理仍可使用", message);
    }

    [Fact]
    public void Failed_rollback_retains_backup_for_startup_recovery()
    {
        var original = new SystemProxyRegistryState(
            new(true, "Dword", "0"), new(false, "", null), new(false, "", null), new(false, "", null));
        var backend = new FakeBackend(original) { ThrowAfterApply = true, ThrowOnRestore = true };
        var manager = new SystemProxyManager(BackupPath, backend);

        Assert.False(manager.TryEnable("127.0.0.1:42003", out _));
        Assert.False(manager.IsManaged);
        Assert.True(manager.HasPendingRollback);
        Assert.True(File.Exists(BackupPath));

        backend.ThrowOnRestore = false;
        var restarted = new SystemProxyManager(BackupPath, backend);
        Assert.True(restarted.TryRecoverPending(out _));
        Assert.Equal(original, backend.State);
        Assert.False(File.Exists(BackupPath));
    }

    [Fact]
    public void Refused_activation_without_registry_changes_clears_its_recovery_backup_on_disconnect()
    {
        var original = new SystemProxyRegistryState(
            new(true, "Dword", "0"), new(true, "String", "previous.proxy:8080"),
            new(true, "String", "localhost"), new(false, "", null));
        var backend = new DeniedBackend(original);
        var manager = new SystemProxyManager(BackupPath, backend);

        Assert.False(manager.TryEnable("127.0.0.1:42005", out var message));

        Assert.Contains("本地代理仍可使用", message);
        Assert.False(manager.IsManaged);
        Assert.True(manager.HasPendingRollback);
        Assert.True(File.Exists(BackupPath));
        Assert.Equal(original, backend.State);

        Assert.True(manager.TryDisable(out var cleanup));
        Assert.Contains("保持原样", cleanup);
        Assert.False(manager.HasPendingRollback);
        Assert.False(File.Exists(BackupPath));
        Assert.Equal(original, backend.State);
        // Only the failed rollback inside TryEnable attempted a restore; disconnect
        // observed unchanged values and did not issue another registry write.
        Assert.Equal(1, backend.RestoreCount);
    }

    [Fact]
    public void Enabling_the_same_listener_twice_does_not_overwrite_the_original_backup()
    {
        var original = new SystemProxyRegistryState(
            new(true, "Dword", "0"), new(false, "", null), new(false, "", null), new(false, "", null));
        var backend = new FakeBackend(original);
        var manager = new SystemProxyManager(BackupPath, backend);
        Assert.True(manager.TryEnable("127.0.0.1:42004", out _));
        var firstBackup = File.ReadAllText(BackupPath);

        Assert.True(manager.TryEnable("127.0.0.1:42004", out _));
        Assert.Equal(1, backend.ApplyCount);
        Assert.Equal(firstBackup, File.ReadAllText(BackupPath));

        Assert.True(manager.TryDisable(out _));
        Assert.Equal(original, backend.State);
    }

    [Fact]
    public void Auto_system_proxy_is_a_local_default_on_clone_and_survives_vault_roundtrip()
    {
        var profile = TestProfiles.Valid();
        Assert.True(profile.AutoSystemProxy);
        profile.AutoSystemProxy = false;
        Assert.False(profile.Clone().AutoSystemProxy);

        var vaultDirectory = Path.Combine(_directory, "vault");
        Directory.CreateDirectory(vaultDirectory);
        var repository = new TsubasaDesk.Core.Storage.ProfileRepository(
            new TsubasaDesk.Core.Storage.ProfileStore(vaultDirectory, new TsubasaDesk.Core.Security.DpapiProtector()));
        var saved = repository.Upsert(profile);
        var reloaded = new TsubasaDesk.Core.Storage.ProfileRepository(
            new TsubasaDesk.Core.Storage.ProfileStore(vaultDirectory, new TsubasaDesk.Core.Security.DpapiProtector())).State.Profiles.Single(p => p.Id == saved.Id);
        Assert.False(saved.AutoSystemProxy);
        Assert.False(reloaded.AutoSystemProxy);
    }

    [Fact]
    public void Log_file_redacts_secrets_and_read_tail_returns_latest_lines()
    {
        var log = new AppLog(_directory);
        var changed = 0;
        log.Changed += () => changed++;
        log.Info("password=first-secret token:second-secret");
        log.Core("{\"password\":\"third-secret\",\"note\":\"keep\"}");
        log.Error("open tsubasa://demo.example/super-secret-link failed");
        log.Warn("last line");

        var all = File.ReadAllText(log.FilePath);
        Assert.DoesNotContain("first-secret", all);
        Assert.DoesNotContain("second-secret", all);
        Assert.DoesNotContain("third-secret", all);
        Assert.DoesNotContain("super-secret-link", all);
        Assert.Contains("••••••", all);
        Assert.Contains("keep", all);
        Assert.Equal(4, changed);
        Assert.Contains("last line", log.ReadTail(2));
        Assert.DoesNotContain("first-secret", log.ReadTail());
        Assert.Single(log.ReadTail(1).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    private sealed class FakeBackend(SystemProxyRegistryState state) : ISystemProxyBackend
    {
        public SystemProxyRegistryState State { get; set; } = state;
        public int ApplyCount { get; private set; }
        public int RestoreCount { get; private set; }
        public bool ThrowAfterApply { get; set; }
        public bool ThrowOnRestore { get; set; }

        public SystemProxyRegistryState Read() => State;

        public void Apply(string server, string bypassList)
        {
            ApplyCount++;
            State = State with
            {
                ProxyEnable = new(true, "Dword", "1"),
                ProxyServer = new(true, "String", server),
                ProxyOverride = new(true, "String", bypassList),
                AutoConfigUrl = ProxyRegistryValue.Missing
            };
            if (ThrowAfterApply) throw new UnauthorizedAccessException("simulated denied registry write");
        }

        public void Restore(SystemProxyRegistryState original)
        {
            RestoreCount++;
            if (ThrowOnRestore) throw new IOException("simulated restore failure");
            State = original;
        }
    }

    private sealed class DeniedBackend(SystemProxyRegistryState state) : ISystemProxyBackend
    {
        public SystemProxyRegistryState State { get; set; } = state;
        public int RestoreCount { get; private set; }
        public SystemProxyRegistryState Read() => State;
        public void Apply(string server, string bypassList) => throw new UnauthorizedAccessException("simulated denied open");
        public void Restore(SystemProxyRegistryState original)
        {
            RestoreCount++;
            throw new UnauthorizedAccessException("simulated denied restore");
        }
    }
}
