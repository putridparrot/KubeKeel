using KubeKeel.Clusters;
using KubeKeel.Settings;
using Microsoft.AspNetCore.Components;

namespace KubeKeel.Services;

/// <summary>
/// The pinned objects, lists and pages (Lens's hotbar), kept in settings. Opening one in another cluster switches the
/// app to it first (its remembered namespace), then goes to the page.
/// </summary>
public sealed class FavouritesState : IDisposable
{
    private readonly ISettingsService settings;
    private readonly IKubernetesClientService client;
    private readonly IClusterManager clusters;
    private readonly NavigationManager navigation;
    private IReadOnlyList<Favourite> _seen;

    public FavouritesState(ISettingsService settings, IKubernetesClientService client, IClusterManager clusters, NavigationManager navigation)
    {
        this.settings = settings;
        this.client = client;
        this.clusters = clusters;
        this.navigation = navigation;
        _seen = settings.Current.Favourites;
        settings.Changed += OnSettingsChanged;
    }

    /// <summary>
    /// Something was pinned or unpinned (anywhere: the nav, a details panel, a list, the palette), so every ★ can
    /// show it straight away.
    /// </summary>
    public event EventHandler? Changed;

    // settings change for many reasons; only a change to the pins is news here
    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        var now = settings.Current.Favourites;
        if (!now.SequenceEqual(_seen))
        {
            _seen = now;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose() => settings.Changed -= OnSettingsChanged;

    public IReadOnlyList<Favourite> All => settings.Current.Favourites;

    public bool IsPinned(string context, string path) => Favourites.IsPinned(All, context, path);

    public void Pin(Favourite favourite) =>
        settings.Update(s => s with { Favourites = Favourites.Pin(s.Favourites, favourite) });

    public void Unpin(string context, string path) =>
        settings.Update(s => s with { Favourites = Favourites.Unpin(s.Favourites, context, path) });

    /// <summary>Pins it, or unpins it when it's pinned already (a ☆ button). Returns whether it's pinned now.</summary>
    public bool Toggle(Favourite favourite)
    {
        if (IsPinned(favourite.Context, favourite.Path))
        {
            Unpin(favourite.Context, favourite.Path);
            return false;
        }

        Pin(favourite);
        return true;
    }

    /// <summary>Opens it: its cluster first if that's another, then the page. False when the cluster has gone.</summary>
    public bool Open(Favourite favourite)
    {
        if (clusters.Contexts.All(c => c.Name != favourite.Context))
        {
            return false;
        }

        if (client.GetCurrentContext() != favourite.Context)
        {
            client.UseContext(favourite.Context, client.GetNamespaceFor(favourite.Context));
        }

        navigation.NavigateTo(favourite.Path);
        return true;
    }
}
