using System.Drawing;
using System.Text.Json;
using Photino.NET;

namespace KubeKeel.Desktop;

/// <summary>
/// Persists the main window's size/position to ~/.kubekeel/window.json (<see cref="AppIdentity.DataFolder"/>) between runs.
/// </summary>
internal sealed record WindowSettings
{
    private static readonly string FilePath = AppIdentity.DataFile("window.json");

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

    /// <summary>
    /// Moves the window onto the main monitor when no monitor shows its title bar, so it can't open somewhere out of
    /// sight (on a monitor that was unplugged since it was last closed). Needs the window created: Photino only lists the
    /// monitors then.
    /// </summary>
    public static void BringOnScreen(PhotinoWindow window, WindowSettings settings)
    {
        try
        {
            if (settings.Left is not { } left || settings.Top is not { } top)
            {
                return;
            }

            var monitors = window.Monitors.ToList();
            if (monitors.Count == 0)
            {
                return;
            }

            // the strip the window is dragged by: enough of it on a monitor and the user can move it themselves
            var titleBar = new Rectangle(left, top, settings.Width, TitleBarHeight);
            if (monitors.Any(m => VisibleEnough(Rectangle.Intersect(m.WorkArea, titleBar))))
            {
                return;
            }

            // the primary monitor (its top-left corner is the desktop's origin); Photino's MainMonitor is just the first listed
            var area = monitors.FirstOrDefault(m => m.MonitorArea.Contains(0, 0), monitors[0]).WorkArea;
            var width = Math.Min(settings.Width, area.Width);
            var height = Math.Min(settings.Height, area.Height);

            // move the restored bounds, so un-maximising later stays on this monitor too
            var maximized = window.Maximized;
            if (maximized)
            {
                window.SetMaximized(false);
            }

            window.SetSize(width, height);
            window.SetLocation(new Point(area.Left + (area.Width - width) / 2, area.Top + (area.Height - height) / 2));

            if (maximized)
            {
                window.SetMaximized(true);
            }
        }
        catch (Exception)
        {
            // keep the saved position rather than fail opening the window
        }
    }

    private const int TitleBarHeight = 32;

    private static bool VisibleEnough(Rectangle visible) => visible is { Width: >= 100, Height: >= TitleBarHeight / 2 };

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
