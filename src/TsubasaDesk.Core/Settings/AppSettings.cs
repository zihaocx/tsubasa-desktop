using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TsubasaDesk.Core.Settings;

public enum AppTheme
{
    Dark,
    Light,
    System
}

public enum CloseWindowAction
{
    Minimize,
    Exit
}

/// <summary>Non-secret desktop preferences. Stored as readable JSON beside the encrypted vault.</summary>
public sealed class AppSettings
{
    public AppTheme Theme { get; set; } = AppTheme.Dark;
    public bool LaunchAtStartup { get; set; }
    public bool AutoConnectOnStartup { get; set; }
    public bool AutoReconnect { get; set; } = true;
    public CloseWindowAction CloseAction { get; set; } = CloseWindowAction.Minimize;

    public AppSettings Clone() => new()
    {
        Theme = Theme,
        LaunchAtStartup = LaunchAtStartup,
        AutoConnectOnStartup = AutoConnectOnStartup,
        AutoReconnect = AutoReconnect,
        CloseAction = CloseAction
    };

    internal void Normalize()
    {
        if (!Enum.IsDefined(Theme)) Theme = AppTheme.Dark;
        if (!Enum.IsDefined(CloseAction)) CloseAction = CloseWindowAction.Minimize;
    }
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string DirectoryPath { get; }
    public string FilePath => Path.Combine(DirectoryPath, "settings.json");

    public SettingsStore(string? directoryPath = null)
    {
        DirectoryPath = string.IsNullOrWhiteSpace(directoryPath) ? Storage.ProfileStore.DefaultDirectory() : directoryPath;
    }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings();
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath, Encoding.UTF8), JsonOptions);
            if (settings is null) return new AppSettings();
            settings.Normalize();
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // Preferences are optional. A damaged or inaccessible file must never block the client.
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var copy = settings.Clone();
        copy.Normalize();
        Directory.CreateDirectory(DirectoryPath);
        var temp = FilePath + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(copy, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, FilePath, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }
}
