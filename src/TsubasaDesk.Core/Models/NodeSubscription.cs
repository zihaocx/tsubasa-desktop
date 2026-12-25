namespace TsubasaDesk.Core.Models;

/// <summary>A subscription source whose downloaded nodes live in the encrypted vault.</summary>
public sealed class NodeSubscription
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = "订阅";
    /// <summary>May contain a private token, so it is stored only inside the DPAPI-encrypted vault.</summary>
    public string Url { get; set; } = "";
    public List<string> ProfileIds { get; set; } = [];
    /// <summary>Subscription node fingerprint → local profile id, used to keep ids and local preferences on refresh.</summary>
    public Dictionary<string, string> NodeKeys { get; set; } = new(StringComparer.Ordinal);
    public DateTimeOffset? LastUpdatedAt { get; set; }
    public string LastMessage { get; set; } = "";

    public static string MakeNodeKey(TunnelProfile profile)
    {
        var name = (profile.Name ?? "").Trim().ToLowerInvariant();
        var servers = string.Join(",", profile.Servers.Select(s => (s ?? "").Trim().ToLowerInvariant()));
        return name + "\u001f" + servers;
    }

    public NodeSubscription Clone()
    {
        return new NodeSubscription
        {
            Id = Id,
            Name = Name,
            Url = Url,
            ProfileIds = [.. ProfileIds],
            NodeKeys = new Dictionary<string, string>(NodeKeys, StringComparer.Ordinal),
            LastUpdatedAt = LastUpdatedAt,
            LastMessage = LastMessage
        };
    }
}
