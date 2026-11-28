using KubePilot.Settings;

namespace KubePilot.Core.Tests;

public class SettingsServiceTests
{
    private static string TempFile() => Path.Combine(Path.GetTempPath(), "kubepilot-tests", Guid.NewGuid().ToString("N"), "settings.json");

    [Fact]
    public void Defaults_FollowSystemTheme_CloseTheDrawer_AndRevealInNavigation()
    {
        var settings = new SettingsService().Current;

        Assert.Equal((ThemeMode.System, DrawerOnTypeChange.Close, true), (settings.Theme, settings.DrawerOnTypeChange, settings.RevealInNavigation));
    }

    [Fact]
    public void HeaderLabels_OnByDefault_AndSaved()
    {
        var path = TempFile();
        Assert.True(new SettingsService(path).Current.ShowHeaderLabels);

        new SettingsService(path).Update(s => s with { ShowHeaderLabels = false });

        Assert.False(new SettingsService(path).Current.ShowHeaderLabels);
    }

    [Fact]
    public void Update_SavesAndReloads_WithEnumsAsNames()
    {
        var path = TempFile();
        var service = new SettingsService(path);
        var changes = 0;
        service.Changed += (_, _) => changes++;

        service.Update(s => s with { Theme = ThemeMode.Dark, RevealInNavigation = false });
        service.Update(s => s with { Theme = ThemeMode.Dark }); // no change: no event, no write

        Assert.Equal(1, changes);
        Assert.Contains("\"Dark\"", File.ReadAllText(path));
        var reloaded = new SettingsService(path).Current;
        Assert.Equal((ThemeMode.Dark, false), (reloaded.Theme, reloaded.RevealInNavigation));
    }

    [Fact]
    public void CorruptOrPartialFile_FallsBackToDefaults()
    {
        var corrupt = TempFile();
        Directory.CreateDirectory(Path.GetDirectoryName(corrupt)!);
        File.WriteAllText(corrupt, "{ not json");
        var partial = TempFile();
        Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
        File.WriteAllText(partial, """{"Theme":"Light"}"""); // e.g. written by an older version

        Assert.Equal(new AppSettings(), new SettingsService(corrupt).Current);
        Assert.Equal(new AppSettings { Theme = ThemeMode.Light }, new SettingsService(partial).Current);
    }
}
