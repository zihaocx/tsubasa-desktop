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
                p.ApplyTransportCompatibility();
                p.ServerCore ??= "";
                if (p.ServerPorts is < 0 or > 64) p.ServerPorts = 0;
            }
            state.BackupNodes = state.BackupNodes is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(state.BackupNodes, StringComparer.Ordinal);
            state.BackupNodes = state.BackupNodes
                .Where(kv => kv.Key != kv.Value &&
                             state.Profiles.Any(p => p.Id == kv.Key) &&
                             state.Profiles.Any(p => p.Id == kv.Value))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            state.Subscriptions ??= [];
            state.Subscriptions = state.Subscriptions.Where(s => s is not null).ToList();
            foreach (var subscription in state.Subscriptions)
            {
                if (string.IsNullOrWhiteSpace(subscription.Id)) subscription.Id = Guid.NewGuid().ToString();
                if (string.IsNullOrWhiteSpace(subscription.Name)) subscription.Name = "订阅";
                subscription.ProfileIds = subscription.ProfileIds?.Where(id => state.Profiles.Any(p => p.Id == id)).Distinct().ToList() ?? [];
                subscription.NodeKeys = subscription.NodeKeys is null
                    ? new Dictionary<string, string>(StringComparer.Ordinal)
                    : new Dictionary<string, string>(subscription.NodeKeys, StringComparer.Ordinal);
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
        var old = next.Profiles[idx];
        if (old.Servers.Count != edited.Servers.Count || !old.Servers.SequenceEqual(edited.Servers))
            RemoveSubscriptionMappingsFor(next, edited.Id);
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
        if (!string.Equals(p.Name, clean, StringComparison.Ordinal)) RemoveSubscriptionMappingsFor(next, id);
        p.Name = clean;
        Commit(next);
        return true;
    }

    public void Delete(string id)
    {
        var next = CloneState();
        next.Profiles.RemoveAll(p => p.Id == id);
        foreach (var key in next.BackupNodes.Where(kv => kv.Key == id || kv.Value == id).Select(kv => kv.Key).ToList())
            next.BackupNodes.Remove(key);
        foreach (var subscription in next.Subscriptions)
        {
            subscription.ProfileIds.RemoveAll(pid => pid == id);
            foreach (var key in subscription.NodeKeys.Where(kv => kv.Value == id).Select(kv => kv.Key).ToList())
                subscription.NodeKeys.Remove(key);
        }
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
        SelectedId = State.SelectedId,
        BackupNodes = new Dictionary<string, string>(State.BackupNodes, StringComparer.Ordinal),
        Subscriptions = State.Subscriptions.Select(s => s.Clone()).ToList()
    };

    public IReadOnlyList<NodeSubscription> Subscriptions => State.Subscriptions;

    public string? GetBackupId(string primaryId) =>
        State.BackupNodes.TryGetValue(primaryId, out var backupId) ? backupId : null;

    public TunnelProfile? ResolveBackup(string primaryId, ISet<string>? excludedIds = null)
    {
        if (!State.BackupNodes.TryGetValue(primaryId, out var backupId)) return null;
        if (backupId == primaryId || excludedIds?.Contains(backupId) == true) return null;
        return State.Profiles.FirstOrDefault(p => p.Id == backupId)?.Clone();
    }

    public bool SetBackup(string primaryId, string? backupId)
    {
        if (State.Profiles.All(p => p.Id != primaryId)) return false;
        var next = CloneState();
        if (string.IsNullOrWhiteSpace(backupId))
        {
            if (!next.BackupNodes.Remove(primaryId)) return true;
        }
        else
        {
            if (backupId == primaryId || next.Profiles.All(p => p.Id != backupId)) return false;
            if (next.BackupNodes.TryGetValue(primaryId, out var current) && current == backupId) return true;
            next.BackupNodes[primaryId] = backupId;
        }
        Commit(next);
        return true;
    }

    public ProfileBatchImportResult ImportMany(IEnumerable<TunnelProfile> incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        var next = CloneState();
        var imported = new List<TunnelProfile>();
        var added = 0;
        var updated = 0;
        foreach (var raw in incoming)
        {
            var final = raw.Clone();
            if (string.IsNullOrWhiteSpace(final.Name)) final.Name = "Tsubasa";
            var duplicate = next.Profiles.FirstOrDefault(p => p.Name == final.Name && p.Servers.SequenceEqual(final.Servers));
            if (duplicate is not null)
            {
                final.Id = duplicate.Id;
                next.Profiles.RemoveAll(p => p.Id == final.Id);
                updated++;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(final.Id) || next.Profiles.Any(p => p.Id == final.Id))
                    final.Id = Guid.NewGuid().ToString();
                added++;
            }
            next.Profiles.Add(final);
            imported.Add(final.Clone());
        }
        if (imported.Count > 0)
        {
            if (next.SelectedId is null || next.Profiles.All(p => p.Id != next.SelectedId))
                next.SelectedId = imported[0].Id;
            Commit(next);
        }
        return new ProfileBatchImportResult(added, updated, imported);
    }

    public SubscriptionSyncResult SyncSubscription(string? subscriptionId, string name, string url,
        IReadOnlyList<TunnelProfile> incoming, DateTimeOffset updatedAt)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        if (incoming.Count == 0) throw new ArgumentException("Subscription must contain at least one node.", nameof(incoming));
        var next = CloneState();
        var record = string.IsNullOrWhiteSpace(subscriptionId)
            ? null
            : next.Subscriptions.FirstOrDefault(s => s.Id == subscriptionId);
        var created = record is null;
        if (record is null)
        {
            record = new NodeSubscription
            {
                Id = string.IsNullOrWhiteSpace(subscriptionId) ? Guid.NewGuid().ToString() : subscriptionId!,
                Name = "订阅",
                Url = ""
            };
            next.Subscriptions.Add(record);
        }
        if (!string.IsNullOrWhiteSpace(name)) record.Name = name.Trim();
        record.Url = url.Trim();

        var oldKeys = new Dictionary<string, string>(record.NodeKeys, StringComparer.Ordinal);
        var newKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        var keptIds = new HashSet<string>(StringComparer.Ordinal);
        var added = 0;
        var updated = 0;
        foreach (var raw in incoming)
        {
            var fingerprint = NodeSubscription.MakeNodeKey(raw);
            if (newKeys.ContainsKey(fingerprint)) continue;
            var final = raw.Clone();
            if (string.IsNullOrWhiteSpace(final.Name)) final.Name = "Tsubasa";
            var existingId = oldKeys.TryGetValue(fingerprint, out var mapped) && next.Profiles.Any(p => p.Id == mapped)
                ? mapped
                : null;
            if (existingId is null)
            {
                if (string.IsNullOrWhiteSpace(final.Id) || next.Profiles.Any(p => p.Id == final.Id))
                    final.Id = Guid.NewGuid().ToString();
                next.Profiles.Add(final);
                added++;
            }
            else
            {
                var index = next.Profiles.FindIndex(p => p.Id == existingId);
                var old = next.Profiles[index];
                final.Id = existingId;
                // Credentials, endpoint and transport follow the subscription; local routing choices stay local.
                final.AutoSystemProxy = old.AutoSystemProxy;
                final.BypassMainland = old.BypassMainland;
                next.Profiles[index] = final;
                updated++;
            }
            newKeys[fingerprint] = final.Id;
            keptIds.Add(final.Id);
        }
        var removedIds = record.ProfileIds.Concat(oldKeys.Values)
            .Distinct(StringComparer.Ordinal)
            .Where(id => !keptIds.Contains(id))
            .ToList();
        next.Profiles.RemoveAll(p => removedIds.Contains(p.Id, StringComparer.Ordinal));
        foreach (var key in next.BackupNodes.Where(kv => removedIds.Contains(kv.Key) || removedIds.Contains(kv.Value)).Select(kv => kv.Key).ToList())
            next.BackupNodes.Remove(key);
        record.ProfileIds = keptIds.ToList();
        record.NodeKeys = newKeys;
        record.LastUpdatedAt = updatedAt;
        record.LastMessage = $"新增 {added} · 更新 {updated} · 移除 {removedIds.Count}";
        if (next.SelectedId is null || next.Profiles.All(p => p.Id != next.SelectedId))
            next.SelectedId = next.Profiles.FirstOrDefault(p => keptIds.Contains(p.Id))?.Id ?? next.Profiles.FirstOrDefault()?.Id;
        Commit(next);
        return new SubscriptionSyncResult(record.Clone(), added, updated, removedIds.Count, created);
    }

    public bool RemoveSubscription(string subscriptionId, bool removeProfiles = true)
    {
        var next = CloneState();
        var record = next.Subscriptions.FirstOrDefault(s => s.Id == subscriptionId);
        if (record is null) return false;
        next.Subscriptions.Remove(record);
        if (removeProfiles)
        {
            var ids = record.ProfileIds.Concat(record.NodeKeys.Values).Distinct(StringComparer.Ordinal).ToList();
            next.Profiles.RemoveAll(p => ids.Contains(p.Id, StringComparer.Ordinal));
            foreach (var key in next.BackupNodes.Where(kv => ids.Contains(kv.Key) || ids.Contains(kv.Value)).Select(kv => kv.Key).ToList())
                next.BackupNodes.Remove(key);
            foreach (var other in next.Subscriptions)
                other.ProfileIds.RemoveAll(id => ids.Contains(id, StringComparer.Ordinal));
            if (next.SelectedId is not null && ids.Contains(next.SelectedId, StringComparer.Ordinal))
                next.SelectedId = next.Profiles.FirstOrDefault()?.Id;
        }
        Commit(next);
        return true;
    }

    private static void RemoveSubscriptionMappingsFor(ProfileState state, string profileId)
    {
        foreach (var subscription in state.Subscriptions)
        {
            subscription.ProfileIds.RemoveAll(id => id == profileId);
            foreach (var key in subscription.NodeKeys.Where(kv => kv.Value == profileId).Select(kv => kv.Key).ToList())
                subscription.NodeKeys.Remove(key);
        }
    }

    // Keep the in-memory vault unchanged when writing fails (for example, a read-only data folder).
    private void Commit(ProfileState next)
    {
        _store.Save(next);
        State = next;
    }
}

public sealed record ProfileBatchImportResult(int Added, int Updated, IReadOnlyList<TunnelProfile> Profiles);

public sealed record SubscriptionSyncResult(
    NodeSubscription Subscription,
    int Added,
    int Updated,
    int Removed,
    bool SubscriptionCreated);
