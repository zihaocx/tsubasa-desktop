namespace TsubasaDesk.Core.Models;

public sealed class ProfileState
{
    public List<TunnelProfile> Profiles { get; set; } = [];
    public string? SelectedId { get; set; }
    /// <summary>Local failover mapping: primary profile id → backup profile id. Stored in the encrypted vault.</summary>
    public Dictionary<string, string> BackupNodes { get; set; } = new(StringComparer.Ordinal);
    public List<NodeSubscription> Subscriptions { get; set; } = [];
}
