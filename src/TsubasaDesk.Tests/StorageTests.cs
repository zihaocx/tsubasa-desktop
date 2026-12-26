using System.Security.Cryptography;
using System.Text;
using TsubasaDesk.Core.Models;
using TsubasaDesk.Core.Security;
using TsubasaDesk.Core.Storage;

namespace TsubasaDesk.Tests;

public sealed class ProfileStoreTests
{
    [Fact]
    public void Missing_vault_loads_as_empty_state()
    {
        using var dir = new TemporaryDirectory();

        var state = new ProfileStore(dir.Path, new FakeProtector()).Load();

        Assert.Empty(state.Profiles);
        Assert.Null(state.SelectedId);
    }

    [Fact]
    public void Save_then_load_roundtrips_profiles_selection_and_every_field()
    {
        using var dir = new TemporaryDirectory();
        var protector = new FakeProtector();
        var store = new ProfileStore(Path.Combine(dir.Path, "nested", "vault"), protector);
        var profile = TestProfiles.Valid();
        profile.ServerCore = "312.25";
        profile.ServerPorts = 8;
        var state = new ProfileState { Profiles = [profile], SelectedId = profile.Id };

        store.Save(state);
        var loaded = store.Load();

        var restored = Assert.Single(loaded.Profiles);
        Assert.Equal(profile.Id, loaded.SelectedId);
        Assert.Equal(profile.Name, restored.Name);
        Assert.Equal(profile.Servers, restored.Servers);
        Assert.Equal(profile.Password, restored.Password);
        Assert.Equal(profile.Paths, restored.Paths);
        Assert.Equal(profile.HopSeconds, restored.HopSeconds);
        Assert.Equal(profile.Dns, restored.Dns);
        Assert.Equal("312.25", restored.ServerCore);
        Assert.Equal(8, restored.ServerPorts);
        Assert.True(File.Exists(store.FilePath));
        Assert.Equal(new string?[] { "profiles.dat" }, Directory.GetFiles(store.DirectoryPath).Select(f => Path.GetFileName(f)).ToArray());
    }

    [Fact]
    public void Load_migrates_a_legacy_tcp_tls_look_to_udp_quic()
    {
        using var dir = new TemporaryDirectory();
        var store = new ProfileStore(dir.Path, new FakeProtector());
        var legacy = TestProfiles.Valid();
        legacy.Transport = "tcp";
        legacy.Look = "tls";
        legacy.Sni = "www.example.org";
        legacy.Obfs = false;
        legacy.ObfsPrefix = "none";
        store.Save(new ProfileState { Profiles = [legacy], SelectedId = legacy.Id });

        var restored = Assert.Single(store.Load().Profiles);

        Assert.Equal("udp", restored.Transport);
        Assert.Equal("quic", restored.Look);
        Assert.Equal("www.example.org", restored.Sni);
        Assert.Empty(TsubasaDesk.Core.Networking.LinkCodec.Validate(restored));
    }

    [Fact]
    public void Vault_has_a_versioned_envelope_and_contains_no_readable_secrets()
    {
        using var dir = new TemporaryDirectory();
        var store = new ProfileStore(dir.Path, new FakeProtector());
        var profile = TestProfiles.Valid("Secret Node Name", "plain-secret-4f0927");
        store.Save(new ProfileState { Profiles = [profile], SelectedId = profile.Id });

        var file = File.ReadAllBytes(store.FilePath);
        var visible = Encoding.UTF8.GetString(file);

        Assert.Equal("TSD1", Encoding.ASCII.GetString(file, 0, 4));
        Assert.DoesNotContain("plain-secret-4f0927", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret Node Name", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("edge.example", visible, StringComparison.Ordinal);
    }

    [Fact]
    public void Vault_written_with_windows_dpapi_is_unreadable_as_plaintext_and_roundtrips()
    {
        using var dir = new TemporaryDirectory();
        var store = new ProfileStore(dir.Path, new DpapiProtector());
        var profile = TestProfiles.Valid("Windows DPAPI 节点", "dpapi-test-not-a-real-credential");
        store.Save(new ProfileState { Profiles = [profile], SelectedId = profile.Id });

        var raw = File.ReadAllBytes(store.FilePath);
        var visible = Encoding.UTF8.GetString(raw);
        var loaded = store.Load();

        Assert.DoesNotContain("dpapi-test-not-a-real-credential", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("Windows DPAPI", visible, StringComparison.Ordinal);
        Assert.Equal("dpapi-test-not-a-real-credential", Assert.Single(loaded.Profiles).Password);
        Assert.Equal(profile.Servers, loaded.Profiles[0].Servers);
        // Reveal neither the ciphertext nor any plaintext in test failure output.
        Assert.True(raw.Length > 64);
    }

    [Fact]
    public void Unknown_file_magic_is_rejected_without_destroying_the_file()
    {
        using var dir = new TemporaryDirectory();
        var store = new ProfileStore(dir.Path, new FakeProtector());
        var original = Encoding.UTF8.GetBytes("XXXXnot-a-tsubasa-vault");
        File.WriteAllBytes(store.FilePath, original);

        Assert.Throws<InvalidDataException>(() => store.Load());
        Assert.Equal(original, File.ReadAllBytes(store.FilePath));
    }

    [Fact]
    public void Corrupted_ciphertext_is_reported_as_invalid_data()
    {
        using var dir = new TemporaryDirectory();
        var store = new ProfileStore(dir.Path, new DpapiProtector());
        var profile = TestProfiles.Valid();
        store.Save(new ProfileState { Profiles = [profile], SelectedId = profile.Id });
        var bytes = File.ReadAllBytes(store.FilePath);
        bytes[^1] ^= 0x5A;
        File.WriteAllBytes(store.FilePath, bytes);

        var error = Assert.Throws<InvalidDataException>(() => store.Load());

        Assert.Contains("损坏", error.Message);
        Assert.IsType<CryptographicException>(error.InnerException);
    }

    [Fact]
    public void Corrupted_plaintext_inside_a_valid_envelope_is_reported_as_invalid_data()
    {
        using var dir = new TemporaryDirectory();
        var protector = new FakeProtector();
        var store = new ProfileStore(dir.Path, protector);
        File.WriteAllBytes(store.FilePath, Encoding.ASCII.GetBytes("TSD1").Concat(protector.Protect(Encoding.UTF8.GetBytes("{broken json"))).ToArray());

        var error = Assert.Throws<InvalidDataException>(() => store.Load());

        Assert.Contains("损坏", error.Message);
        Assert.IsType<System.Text.Json.JsonException>(error.InnerException);
    }

    [Fact]
    public void Load_repairs_dangling_selection_and_missing_identifier()
    {
        using var dir = new TemporaryDirectory();
        var protector = new FakeProtector();
        var store = new ProfileStore(dir.Path, protector);
        var json = """{"profiles":[{"id":"","name":"Recovered","servers":null,"dns":null}],"selectedId":"missing"}""";
        File.WriteAllBytes(store.FilePath, Encoding.ASCII.GetBytes("TSD1").Concat(protector.Protect(Encoding.UTF8.GetBytes(json))).ToArray());

        var state = store.Load();

        var profile = Assert.Single(state.Profiles);
        Assert.False(string.IsNullOrWhiteSpace(profile.Id));
        Assert.Equal(profile.Id, state.SelectedId);
        Assert.Empty(profile.Servers);
        Assert.Empty(profile.Dns);
    }

    [Fact]
    public void Default_directory_honours_explicit_override_and_write_probe()
    {
        var original = Environment.GetEnvironmentVariable("TSUBASA_DESK_DATA_DIR");
        using var dir = new TemporaryDirectory();
        var custom = Path.Combine(dir.Path, "custom location", "data");
        try
        {
            Environment.SetEnvironmentVariable("TSUBASA_DESK_DATA_DIR", custom);
            Assert.Equal(custom, ProfileStore.DefaultDirectory());
            Assert.True(ProfileStore.CanWriteTo(custom));
            Assert.False(ProfileStore.CanWriteTo(Path.Combine(custom, "bad\0name")));
            Assert.Empty(Directory.GetFiles(custom));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TSUBASA_DESK_DATA_DIR", original);
        }
    }

    [Fact]
    public void Dpapi_protector_roundtrips_unicode_uses_random_ciphertext_and_rejects_tampering()
    {
        var protector = new DpapiProtector();
        var plaintext = Encoding.UTF8.GetBytes("连接密码-🔐-roundtrip");

        var first = protector.Protect(plaintext);
        var second = protector.Protect(plaintext);

        Assert.Equal(plaintext, protector.Unprotect(first));
        Assert.False(first.SequenceEqual(plaintext));
        Assert.False(first.SequenceEqual(second));
        first[^1] ^= 0x01;
        Assert.Throws<CryptographicException>(() => protector.Unprotect(first));
        Assert.Throws<CryptographicException>(() => protector.Unprotect([1, 2, 3, 4]));
    }
}

public sealed class ProfileRepositoryTests
{
    private static (ProfileStore Store, FakeProtector Protector, ProfileRepository Repo) Create(string path, FakeProtector? protector = null)
    {
        var p = protector ?? new FakeProtector();
        var s = new ProfileStore(path, p);
        return (s, p, new ProfileRepository(s));
    }

    [Fact]
    public void Upsert_persists_and_selects_new_node_and_returns_an_independent_copy()
    {
        using var dir = new TemporaryDirectory();
        var (_, _, repo) = Create(dir.Path);
        var profile = TestProfiles.Valid();
        profile.Id = "";

        var saved = repo.Upsert(profile);

        Assert.False(string.IsNullOrWhiteSpace(saved.Id));
        Assert.Equal(saved.Id, repo.State.SelectedId);
        Assert.Single(repo.State.Profiles);
        saved.Name = "mutated outside repository";
        saved.Servers.Clear();
        Assert.Equal("东京 · 主节点", repo.State.Profiles[0].Name);
        Assert.Equal(2, repo.State.Profiles[0].Servers.Count);
        var reopened = new ProfileRepository(new ProfileStore(dir.Path, new FakeProtector()));
        Assert.Equal(repo.State.Profiles[0].Name, Assert.Single(reopened.State.Profiles).Name);
        Assert.Equal(saved.Id, reopened.State.SelectedId);
    }

    [Fact]
    public void Upsert_deduplicates_same_name_and_server_list_and_updates_in_place()
    {
        using var dir = new TemporaryDirectory();
        var (_, _, repo) = Create(dir.Path);
        var first = TestProfiles.Valid();
        repo.Upsert(first);
        var changed = first.Clone();
        changed.Id = "another-random-id";
        changed.Password = "rotated password";
        changed.Paths = 10;

        var saved = repo.Upsert(changed);

        var only = Assert.Single(repo.State.Profiles);
        Assert.Equal(first.Id, saved.Id);
        Assert.Equal("rotated password", only.Password);
        Assert.Equal(10, only.Paths);
        Assert.Equal(first.Id, repo.State.SelectedId);
    }

    [Fact]
    public void Upsert_keeps_node_when_name_or_endpoint_list_changes()
    {
        using var dir = new TemporaryDirectory();
        var (_, _, repo) = Create(dir.Path);
        var first = TestProfiles.Valid();
        repo.Upsert(first);
        var renamed = first.Clone();
        renamed.Id = "id-for-new-node";
        renamed.Name = "大阪 · 备用";
        var endpointChanged = first.Clone();
        endpointChanged.Id = "id-for-third-node";
        endpointChanged.Servers.Add("third.example:15300");

        repo.Upsert(renamed);
        repo.Upsert(endpointChanged);

        Assert.Equal(3, repo.State.Profiles.Count);
        Assert.Equal(3, repo.State.Profiles.Select(p => p.Id).Distinct().Count());
        Assert.Contains(repo.State.Profiles, p => p.Name == "大阪 · 备用");
    }

    [Fact]
    public void Update_replaces_existing_profile_without_changing_selection_or_list_position()
    {
        using var dir = new TemporaryDirectory();
        var (_, _, repo) = Create(dir.Path);
        var first = TestProfiles.Valid("First");
        var second = TestProfiles.Valid("Second");
        first.Id = "first-id";
        second.Id = "second-id";
        repo.Upsert(first);
        repo.Upsert(second);
        var edited = first.Clone();
        edited.Name = "First edited";
        edited.Servers.Add("new.example:15300");
        edited.Obfs = false;

        Assert.True(repo.Update(edited));
        edited.Name = "MUTATED AFTER UPDATE";
        edited.Servers.Clear();

        Assert.Equal(new[] { first.Id, second.Id }, repo.State.Profiles.Select(p => p.Id));
        Assert.Equal(second.Id, repo.State.SelectedId);
        Assert.Equal("First edited", repo.State.Profiles[0].Name);
        Assert.Equal(3, repo.State.Profiles[0].Servers.Count);
        Assert.False(repo.State.Profiles[0].Obfs);
        var missing = first.Clone();
        missing.Id = "not-there";
        Assert.False(repo.Update(missing));
    }

    [Fact]
    public void Rename_trims_valid_names_rejects_invalid_ones_and_persists()
    {
        using var dir = new TemporaryDirectory();
        var (_, _, repo) = Create(dir.Path);
        repo.Upsert(TestProfiles.Valid("Old"));
        var id = repo.State.SelectedId!;

        Assert.True(repo.Rename(id, "  AWS KR  "));
        Assert.Equal("AWS KR", repo.State.Profiles[0].Name);
        Assert.False(repo.Rename(id, ""));
        Assert.False(repo.Rename(id, "   "));
        Assert.False(repo.Rename(id, new string('x', 81)));
        Assert.False(repo.Rename("missing", "Valid"));
        Assert.Equal("AWS KR", repo.State.Profiles[0].Name);
        Assert.Equal("AWS KR", new ProfileRepository(new ProfileStore(dir.Path, new FakeProtector())).State.Profiles[0].Name);
        Assert.True(repo.Rename(id, new string('x', 80)));
    }

    [Fact]
    public void Delete_selected_node_selects_next_available_or_none_when_empty()
    {
        using var dir = new TemporaryDirectory();
        var (_, _, repo) = Create(dir.Path);
        var first = TestProfiles.Valid("First");
        var second = TestProfiles.Valid("Second");
        first.Id = "first-id";
        second.Id = "second-id";
        repo.Upsert(first);
        repo.Upsert(second);

        repo.Delete("first-id");

        Assert.Equal("second-id", Assert.Single(repo.State.Profiles).Id);
        Assert.Equal(second.Id, repo.State.SelectedId);
        repo.Delete(second.Id);
        Assert.Empty(repo.State.Profiles);
        Assert.Null(repo.State.SelectedId);
        Assert.Empty(new ProfileRepository(new ProfileStore(dir.Path, new FakeProtector())).State.Profiles);
    }

    [Fact]
    public void Delete_unselected_node_preserves_current_selection()
    {
        using var dir = new TemporaryDirectory();
        var (_, _, repo) = Create(dir.Path);
        var first = TestProfiles.Valid("First");
        var second = TestProfiles.Valid("Second");
        first.Id = "first-id";
        second.Id = "second-id";
        repo.Upsert(first);
        repo.Upsert(second);

        repo.Delete(first.Id);

        Assert.Equal(second.Id, repo.State.SelectedId);
        Assert.Equal("Second", Assert.Single(repo.State.Profiles).Name);
    }

    [Fact]
    public void Select_accepts_only_existing_ids_and_persists_choice()
    {
        using var dir = new TemporaryDirectory();
        var (_, protector, repo) = Create(dir.Path);
        var first = TestProfiles.Valid("First");
        var second = TestProfiles.Valid("Second");
        first.Id = "first-id";
        second.Id = "second-id";
        repo.Upsert(first);
        repo.Upsert(second);
        var writesBefore = protector.ProtectCalls;

        repo.Select("missing");
        repo.Select(second.Id); // already active

        Assert.Equal(writesBefore, protector.ProtectCalls);
        Assert.Equal(second.Id, repo.State.SelectedId);
        repo.Select(first.Id);
        Assert.Equal(first.Id, repo.State.SelectedId);
        Assert.Equal(first.Id, new ProfileRepository(new ProfileStore(dir.Path, protector)).State.SelectedId);
    }

    [Fact]
    public void Failed_save_rolls_back_in_memory_state_and_leaves_previous_vault_intact()
    {
        using var dir = new TemporaryDirectory();
        var (store, protector, repo) = Create(dir.Path);
        var first = TestProfiles.Valid("Original");
        repo.Upsert(first);
        var before = File.ReadAllBytes(store.FilePath);
        protector.FailOnProtect = new IOException("disk full");

        var error = Assert.Throws<IOException>(() => repo.Upsert(TestProfiles.Valid("Must not stick")));

        Assert.Equal("disk full", error.Message);
        Assert.Single(repo.State.Profiles);
        Assert.Equal("Original", repo.State.Profiles[0].Name);
        Assert.Equal(first.Id, repo.State.SelectedId);
        Assert.Equal(before, File.ReadAllBytes(store.FilePath));
        Assert.Throws<IOException>(() => repo.Rename(first.Id, "Also must not stick"));
        Assert.Equal("Original", repo.State.Profiles[0].Name);
        Assert.Single(Directory.GetFiles(dir.Path));

        protector.FailOnProtect = null;
        var second = TestProfiles.Valid("Now succeeds");
        second.Id = "";
        repo.Upsert(second);
        Assert.Equal(2, repo.State.Profiles.Count);
        Assert.Equal(2, new ProfileRepository(store).State.Profiles.Count);
    }
}
