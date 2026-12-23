namespace TsubasaDesk.Core.Models;

public sealed class ProfileState
{
    public List<TunnelProfile> Profiles { get; set; } = [];
    public string? SelectedId { get; set; }
}
