using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using TsubasaDesk.Core.Models;
using TsubasaDesk.Core.Security;

namespace TsubasaDesk.Core.Storage;

/// <summary>
/// A single DPAPI-encrypted vault containing profiles, their update timestamps,
/// and the selected node. Writes replace the vault atomically.
/// </summary>
public sealed class ProfileStore
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("TSD1");
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };
    private readonly ISecretProtector _protector;

    public string DirectoryPath { get; }
    public string FilePath => Path.Combine(DirectoryPath, "profiles.dat");

    public ProfileStore(string directoryPath, ISecretProtector protector)
    {
        DirectoryPath = directoryPath ?? throw new ArgumentNullException(nameof(directoryPath));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    public static string DefaultDirectory()
    {
        var overridden = Environment.GetEnvironmentVariable("TSUBASA_DESK_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overridden)) return overridden;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(local)) candidates.Add(Path.Combine(local, "TsubasaDesk"));
        if (!string.IsNullOrWhiteSpace(roaming)) candidates.Add(Path.Combine(roaming, "TsubasaDesk"));
        if (!string.IsNullOrWhiteSpace(profile)) candidates.Add(Path.Combine(profile, ".tsubasa-desk"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "UserData"));
        return candidates.FirstOrDefault(CanWriteTo) ?? candidates[^1];
    }

    /// <summary>Checks that a directory can be created and written before choosing it for the vault.</summary>
    public static bool CanWriteTo(string directory)
    {
        var probe = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(directory);
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte(0);
            }
            File.Delete(probe);
            return true;
        }
        catch
        {
            try { if (File.Exists(probe)) File.Delete(probe); } catch { }
            return false;
        }
    }

    public ProfileState Load()
    {
        if (!File.Exists(FilePath)) return new ProfileState();
        try
        {
            var bytes = File.ReadAllBytes(FilePath);
            if (bytes.Length <= Magic.Length || !bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic))
                throw new InvalidDataException("节点库文件格式无法识别。");
            var plain = _protector.Unprotect(bytes[Magic.Length..]);
            var state = JsonSerializer.Deserialize<ProfileState>(plain, JsonOptions) ?? new ProfileState();
            state.Profiles ??= [];
            state.Profiles = state.Profiles.Where(p => p is not null).ToList();
            foreach (var p in state.Profiles)
            {
                p.Servers ??= [];
                p.Dns ??= [];
                if (string.IsNullOrWhiteSpace(p.Id)) p.Id = Guid.NewGuid().ToString();
            }
            if (state.SelectedId is null || state.Profiles.All(p => p.Id != state.SelectedId)) state.SelectedId = state.Profiles.FirstOrDefault()?.Id;
            return state;
        }
        catch (InvalidDataException) { throw; }
        catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException or NotSupportedException)
        {
            throw new InvalidDataException("节点库内容损坏，无法读取。", ex);
        }
    }

    public void Save(ProfileState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        Directory.CreateDirectory(DirectoryPath);
        var plain = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
        var sealedBytes = _protector.Protect(plain);
        var temp = FilePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Magic);
                stream.Write(sealedBytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}

/// <summary>Application-level list operations, matching ProfileStore.kt semantics.</summary>
public sealed class ProfileRepository
{
    private readonly ProfileStore _store;
    public ProfileState State { get; private set; }

    public ProfileRepository(ProfileStore store)
    {
        _store = store;
        State = store.Load();
    }

    public TunnelProfile Upsert(TunnelProfile profile)
    {
        var next = CloneState();
        var duplicate = next.Profiles.FirstOrDefault(p => p.Name == profile.Name && p.Servers.SequenceEqual(profile.Servers));
        var final = profile.Clone();
        if (string.IsNullOrWhiteSpace(final.Id)) final.Id = Guid.NewGuid().ToString();
        if (duplicate is not null) final.Id = duplicate.Id;
        next.Profiles.RemoveAll(p => p.Id == final.Id);
        next.Profiles.Add(final);
        next.SelectedId = final.Id;
        Commit(next);
        // Do not hand callers a mutable alias of the committed in-memory state.
        return final.Clone();
    }

    public bool Update(TunnelProfile edited)
    {
        var next = CloneState();
        var idx = next.Profiles.FindIndex(p => p.Id == edited.Id);
        if (idx < 0) return false;
        next.Profiles[idx] = edited.Clone();
        Commit(next);
        return true;
    }

    public bool Rename(string id, string newName)
    {
        var clean = newName.Trim();
        if (clean.Length is 0 or > 80) return false;
        var next = CloneState();
        var p = next.Profiles.FirstOrDefault(x => x.Id == id);
        if (p is null) return false;
        p.Name = clean;
        Commit(next);
        return true;
    }

    public void Delete(string id)
    {
        var next = CloneState();
        next.Profiles.RemoveAll(p => p.Id == id);
        if (next.SelectedId == id) next.SelectedId = next.Profiles.FirstOrDefault()?.Id;
        Commit(next);
    }

    public void Select(string id)
    {
        if (State.SelectedId == id || State.Profiles.All(p => p.Id != id)) return;
        var next = CloneState();
        next.SelectedId = id;
        Commit(next);
    }

    private ProfileState CloneState() => new()
    {
        Profiles = State.Profiles.Select(p => p.Clone()).ToList(),
        SelectedId = State.SelectedId
    };

    // Keep the in-memory vault unchanged when writing fails (for example, a read-only data folder).
    private void Commit(ProfileState next)
    {
        _store.Save(next);
        State = next;
    }
}
