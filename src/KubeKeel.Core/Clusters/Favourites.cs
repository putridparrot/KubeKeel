namespace KubeKeel.Clusters;

/// <summary>
/// Something pinned for one click back (Lens's hotbar): an object, a list or a page, in a cluster.
/// </summary>
/// <param name="Path">The app path it opens: "/r/apps/v1/deployments?select=shop%2Fweb", "/overview"...</param>
/// <param name="Title">What it's called in the nav: "Deployment web", "Deployments", "Overview".</param>
/// <param name="Kind">An object's kind, a list's title, or null for a page; shown faintly beside the title.</param>
public sealed record Favourite(string Context, string Path, string Title, string? Kind = null);

/// <summary>Pinning and unpinning (no duplicates; the newest last), and the path for an object or list.</summary>
public static class Favourites
{
    public const int Max = 50;

    /// <summary>The path that opens an object: its list with it selected.</summary>
    public static string ObjectPath(string routePath, string key) => $"{routePath}?select={Uri.EscapeDataString(key)}";

    public static bool IsPinned(IReadOnlyList<Favourite> favourites, string context, string path) =>
        favourites.Any(f => f.Context == context && SamePath(f.Path, path));

    /// <summary>Pins it (once: pinning again keeps the first); past <see cref="Max"/>, the oldest goes.</summary>
    public static IReadOnlyList<Favourite> Pin(IReadOnlyList<Favourite> favourites, Favourite favourite) =>
        IsPinned(favourites, favourite.Context, favourite.Path)
            ? favourites
            : favourites.Append(favourite).TakeLast(Max).ToList();

    public static IReadOnlyList<Favourite> Unpin(IReadOnlyList<Favourite> favourites, string context, string path) =>
        favourites.Where(f => !(f.Context == context && SamePath(f.Path, path))).ToList();

    // "/r/core/v1/pods" and "/r/core/v1/pods/" are the same list
    private static bool SamePath(string a, string b) => string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.Ordinal);
}
