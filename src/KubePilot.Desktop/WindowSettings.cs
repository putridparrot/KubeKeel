using System.Text.Json;
using Photino.NET;

namespace KubePilot.Desktop;

/// <summary>
/// Persists the main window's size/position to ~/.kubepilot/window.json between runs.
/// </summary>
internal sealed record WindowSettings
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kubepilot", "window.json");

    public int Width { get; init; } = 1400;
    public int Height { get; init; } = 900;
    public int? Left { get; init; }
    public int? Top { get; init; }
    public bool Maximized { get; init; }

    public static WindowSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var settings = JsonSerializer.Deserialize<WindowSettings>(File.ReadAllText(FilePath));
                if (settings is { Width: > 200, Height: > 200 })
                {
                    return settings;
                }
            }
        }
        catch (Exception)
        {
            // corrupt or unreadable settings fall back to defaults
        }

        return new WindowSettings();
    }

    public static void Save(PhotinoWindow window)
    {
        try
        {
            var current = Load();
            // keep the restored bounds when maximised so un-maximising next run is sensible
            var settings = window.Maximized
                ? current with { Maximized = true }
                : new WindowSettings
                {
                    Width = window.Width,
                    Height = window.Height,
                    Left = window.Left,
                    Top = window.Top,
                    Maximized = false
                };

            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings));
        }
        catch (Exception)
        {
            // never block closing the app because settings couldn't be written
        }
    }
}
