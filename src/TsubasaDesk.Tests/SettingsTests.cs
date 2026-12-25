using System.Text;
using TsubasaDesk.Core.Settings;

namespace TsubasaDesk.Tests;

public sealed class SettingsTests
{
    [Fact]
    public void Missing_settings_use_dark_manual_start_and_minimize_on_close()
    {
        using var dir = new TemporaryDirectory();

        var settings = new SettingsStore(dir.Path).Load();

        Assert.Equal(AppTheme.Dark, settings.Theme);
        Assert.False(settings.LaunchAtStartup);
        Assert.False(settings.AutoConnectOnStartup);
        Assert.True(settings.AutoReconnect);
        Assert.Equal(CloseWindowAction.Minimize, settings.CloseAction);
        Assert.False(File.Exists(Path.Combine(dir.Path, "settings.json")));
    }

    [Fact]
    public void Settings_roundtrip_as_readable_json_without_leaving_temp_files()
    {
        using var dir = new TemporaryDirectory();
        var store = new SettingsStore(Path.Combine(dir.Path, "preferences"));
        store.Save(new AppSettings
        {
            Theme = AppTheme.Light,
            LaunchAtStartup = true,
            AutoConnectOnStartup = true,
            AutoReconnect = false,
            CloseAction = CloseWindowAction.Exit
        });

        var loaded = store.Load();
        var raw = File.ReadAllText(store.FilePath, Encoding.UTF8);

        Assert.Equal(AppTheme.Light, loaded.Theme);
        Assert.True(loaded.LaunchAtStartup);
        Assert.True(loaded.AutoConnectOnStartup);
        Assert.False(loaded.AutoReconnect);
        Assert.Equal(CloseWindowAction.Exit, loaded.CloseAction);
        Assert.Contains("\"Theme\": \"Light\"", raw, StringComparison.Ordinal);
        Assert.Contains("\"AutoConnectOnStartup\": true", raw, StringComparison.Ordinal);
        Assert.Contains("\"AutoReconnect\": false", raw, StringComparison.Ordinal);
        Assert.Contains("\"CloseAction\": \"Exit\"", raw, StringComparison.Ordinal);
        Assert.Equal(new[] { "settings.json" }, Directory.GetFiles(store.DirectoryPath).Select(Path.GetFileName).ToArray());
    }

    [Fact]
    public void Saved_settings_replace_previous_values()
    {
        using var dir = new TemporaryDirectory();
        var store = new SettingsStore(dir.Path);
        store.Save(new AppSettings { Theme = AppTheme.Light, LaunchAtStartup = true, CloseAction = CloseWindowAction.Exit });

        store.Save(new AppSettings { Theme = AppTheme.Dark, LaunchAtStartup = false, CloseAction = CloseWindowAction.Minimize });
        var loaded = store.Load();

        Assert.Equal(AppTheme.Dark, loaded.Theme);
        Assert.False(loaded.LaunchAtStartup);
        Assert.False(loaded.AutoConnectOnStartup);
        Assert.True(loaded.AutoReconnect);
        Assert.Equal(CloseWindowAction.Minimize, loaded.CloseAction);
    }

    [Fact]
    public void Damaged_or_empty_settings_fall_back_to_defaults()
    {
        using var dir = new TemporaryDirectory();
        var store = new SettingsStore(dir.Path);
        foreach (var raw in new[] { "{not json", "null", "" })
        {
            File.WriteAllText(store.FilePath, raw, Encoding.UTF8);

            var loaded = store.Load();

            Assert.Equal(AppTheme.Dark, loaded.Theme);
            Assert.False(loaded.LaunchAtStartup);
            Assert.False(loaded.AutoConnectOnStartup);
            Assert.True(loaded.AutoReconnect);
            Assert.Equal(CloseWindowAction.Minimize, loaded.CloseAction);
        }
    }

    [Theory]
    [InlineData("{\"Theme\":\"Sepia\",\"LaunchAtStartup\":true,\"CloseAction\":\"Minimize\"}")]
    [InlineData("{\"Theme\":\"Dark\",\"LaunchAtStartup\":true,\"CloseAction\":\"Explode\"}")]
    public void Unknown_enum_names_fall_back_to_safe_defaults(string raw)
    {
        using var dir = new TemporaryDirectory();
        var store = new SettingsStore(dir.Path);
        File.WriteAllText(store.FilePath, raw, Encoding.UTF8);

        var loaded = store.Load();

        Assert.Equal(AppTheme.Dark, loaded.Theme);
        Assert.False(loaded.LaunchAtStartup);
        Assert.False(loaded.AutoConnectOnStartup);
        Assert.True(loaded.AutoReconnect);
        Assert.Equal(CloseWindowAction.Minimize, loaded.CloseAction);
    }

    [Fact]
    public void Unknown_numeric_enum_is_normalized_without_discarding_valid_preferences()
    {
        using var dir = new TemporaryDirectory();
        var store = new SettingsStore(dir.Path);
        File.WriteAllText(store.FilePath, "{\"Theme\":99,\"LaunchAtStartup\":true,\"CloseAction\":\"Exit\"}", Encoding.UTF8);

        var loaded = store.Load();

        Assert.Equal(AppTheme.Dark, loaded.Theme);
        Assert.True(loaded.LaunchAtStartup);
        Assert.False(loaded.AutoConnectOnStartup);
        Assert.True(loaded.AutoReconnect);
        Assert.Equal(CloseWindowAction.Exit, loaded.CloseAction);
    }

    [Fact]
    public void Follow_system_theme_is_a_valid_persisted_choice()
    {
        using var dir = new TemporaryDirectory();
        var store = new SettingsStore(dir.Path);
        store.Save(new AppSettings { Theme = AppTheme.System });

        var loaded = store.Load();

        Assert.Equal(AppTheme.System, loaded.Theme);
        Assert.Contains("\"Theme\": \"System\"", File.ReadAllText(store.FilePath, Encoding.UTF8), StringComparison.Ordinal);
    }

    [Fact]
    public void Startup_registration_quotes_the_executable_and_is_disabled_when_absent()
    {
        var valueName = "TsubasaDesk-Test-" + Guid.NewGuid().ToString("N");
        var registration = new StartupRegistration(Path.Combine(Path.GetTempPath(), "TsubasaDesk-test", "TsubasaDesk.exe"), valueName);

        Assert.Equal($"\"{registration.ExecutablePath}\" {StartupRegistration.AutostartArgument}", registration.Command);
        Assert.True(StartupRegistration.IsAutostartLaunch(new[] { "--autostart" }));
        Assert.True(StartupRegistration.IsAutostartLaunch(new[] { "tsubasa://import/v1/test", "--AUTOSTART" }));
        Assert.False(StartupRegistration.IsAutostartLaunch(Array.Empty<string>()));
        Assert.False(StartupRegistration.IsAutostartLaunch(new[] { "--autostart-other" }));
        Assert.False(registration.IsEnabled());
        Assert.Throws<ArgumentException>(() => new StartupRegistration(" "));
        Assert.Throws<ArgumentException>(() => new StartupRegistration(registration.ExecutablePath, " "));
    }

    [Fact]
    public void Startup_folder_registration_creates_and_removes_only_its_own_shortcut()
    {
        using var dir = new TemporaryDirectory();
        var previous = Environment.GetEnvironmentVariable("TSUBASA_DESK_STARTUP_DIR");
        try
        {
            Environment.SetEnvironmentVariable("TSUBASA_DESK_STARTUP_DIR", dir.Path);
            var valueName = "TsubasaDesk-Test-" + Guid.NewGuid().ToString("N");
            var executable = Path.Combine(dir.Path, "Tsubasa Desk.exe");
            var registration = new StartupRegistration(executable, valueName);
            Assert.Equal(Path.Combine(dir.Path, valueName + ".lnk"), registration.ShortcutPath);
            Assert.False(registration.IsEnabled());

            registration.SetEnabled(true);
            Assert.True(registration.IsEnabled());
            Assert.True(File.Exists(registration.ShortcutPath));
            Assert.False(new StartupRegistration(executable + ".other", valueName).IsEnabled());

            registration.SetEnabled(false);
            Assert.False(registration.IsEnabled());
            Assert.False(File.Exists(registration.ShortcutPath));
        }
        finally { Environment.SetEnvironmentVariable("TSUBASA_DESK_STARTUP_DIR", previous); }
    }
}
