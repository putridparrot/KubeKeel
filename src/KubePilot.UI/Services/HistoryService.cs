using KubePilot.Navigation;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;

namespace KubePilot.Services;

/// <summary>
/// Back and forward for the page headings (and the mouse buttons and Alt+←/→): <see cref="NavigationHistory"/> fed
/// from the app's navigations, restoring the namespace a page was viewed in when going back to it.
/// </summary>
public sealed class HistoryService : IDisposable
{
    private readonly NavigationManager _navigation;
    private readonly IKubernetesClientService _kubernetes;
    private readonly NavigationHistory _history = new();

    public HistoryService(NavigationManager navigation, IKubernetesClientService kubernetes)
    {
        _navigation = navigation;
        _kubernetes = kubernetes;
        _navigation.LocationChanged += OnLocationChanged;
        _kubernetes.NamespaceChanged += OnNamespaceChanged;
        Record(_navigation.Uri);
    }

    /// <summary>Raised when back or forward becomes (un)available.</summary>
    public event EventHandler? Changed
    {
        add => _history.Changed += value;
        remove => _history.Changed -= value;
    }

    public bool CanGoBack => _history.CanGoBack;
    public bool CanGoForward => _history.CanGoForward;

    public void Back() => Go(_history.Back());
    public void Forward() => Go(_history.Forward());

    /// <summary>The page now shows something else without navigating (a row picked): <paramref name="uri"/> brings it back.</summary>
    public void ReplaceCurrent(string uri) => _history.ReplaceCurrentUrl(Relative(uri));

    private void Go(HistoryEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        // same context: put back the namespace that page was showing (before navigating, so it loads in it)
        if (entry.Context == _kubernetes.GetCurrentContext() && entry.Namespace is not null && entry.Namespace != _kubernetes.GetCurrentNamespace())
        {
            _kubernetes.SetNamespace(entry.Namespace);
        }

        _navigation.NavigateTo(entry.Url);
    }

    private void OnLocationChanged(object? sender, LocationChangedEventArgs e) => Record(e.Location);

    private void Record(string uri) => _history.Visited(Relative(uri), _kubernetes.GetCurrentContext(), _kubernetes.GetCurrentNamespace());

    private void OnNamespaceChanged(object? sender, EventArgs e) =>
        _history.NamespaceChanged(_kubernetes.GetCurrentContext(), _kubernetes.GetCurrentNamespace());

    private string Relative(string uri) => "/" + _navigation.ToBaseRelativePath(uri);

    public void Dispose()
    {
        _navigation.LocationChanged -= OnLocationChanged;
        _kubernetes.NamespaceChanged -= OnNamespaceChanged;
    }
}
