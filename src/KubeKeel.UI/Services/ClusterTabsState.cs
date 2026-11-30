using KubeKeel.Clusters;
using KubeKeel.Settings;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;

namespace KubeKeel.Services;

/// <summary>
/// Several clusters at once, as tabs: the showing tab follows the app (its page, the cluster it's switched to); picking
/// another tab switches the app to that tab's cluster, namespace (remembered per cluster) and page. Watchers linger in
/// the shared pool, so going back to a tab shows its lists straight away. Saved in settings, so tabs come back at the
/// next start.
/// </summary>
public sealed class ClusterTabsState : IDisposable
{
    private readonly IKubernetesClientService _client;
    private readonly IClusterManager _clusters;
    private readonly ISettingsService _settings;
    private readonly NavigationManager _navigation;
    private ClusterTabSet _set;
    private bool _switching;

    public ClusterTabsState(IKubernetesClientService client, IClusterManager clusters, ISettingsService settings, NavigationManager navigation)
    {
        _client = client;
        _clusters = clusters;
        _settings = settings;
        _navigation = navigation;
        _set = ClusterTabSet.Restore(settings.Current.ClusterTabs, settings.Current.ActiveClusterTab,
            NullIfEmpty(client.GetCurrentContext()), clusters.Contexts.Select(c => c.Name));
        _set = _set.WithPath(CurrentPath());

        client.ContextChanged += OnContextChanged;
        navigation.LocationChanged += OnLocationChanged;
    }

    public IReadOnlyList<ClusterTab> Tabs => _set.Tabs;
    public int Active => _set.Active;

    /// <summary>The strip shows with two tabs or more, or while a new one is being picked.</summary>
    public bool Visible => _set.Tabs.Count > 1 || Picking;

    /// <summary>The "open a cluster in a new tab" picker is open (from the header's + button).</summary>
    public bool Picking { get; private set; }

    public event EventHandler? Changed;

    public void StartPicking()
    {
        Picking = true;
        Raise();
    }

    public void StopPicking()
    {
        Picking = false;
        Raise();
    }

    /// <summary>Opens <paramref name="context"/> in a new tab, on its Overview, and shows it.</summary>
    public void Open(string context)
    {
        Picking = false;
        var set = _set.Open(context, "/overview");
        Show(set);
    }

    public void Select(int index)
    {
        if (index == _set.Active || index < 0 || index >= _set.Tabs.Count)
        {
            return;
        }

        Show(_set.Select(index));
    }

    public void Close(int index)
    {
        if (_set.Tabs.Count <= 1)
        {
            return;
        }

        var closingShown = index == _set.Active;
        var set = _set.Close(index);
        if (closingShown)
        {
            Show(set);
        }
        else
        {
            Save(set);
        }
    }

    // switch the app to the set's showing tab: its cluster (in its own namespace), then its page
    private void Show(ClusterTabSet set)
    {
        var tab = set.Current;
        if (_clusters.Contexts.All(c => c.Name != tab.Context))
        {
            // gone from the kubeconfig since: drop the tab and show its neighbour (checked the same way)
            if (set.Tabs.Count > 1)
            {
                Show(set.Close(set.Active));
            }

            return;
        }

        Save(set);
        _switching = true;
        try
        {
            if (_client.GetCurrentContext() != tab.Context)
            {
                _client.UseContext(tab.Context, _client.GetNamespaceFor(tab.Context));
            }
        }
        finally
        {
            _switching = false;
        }

        _navigation.NavigateTo(tab.Path ?? "/overview");
    }

    private void OnContextChanged(object? sender, EventArgs e)
    {
        if (!_switching && NullIfEmpty(_client.GetCurrentContext()) is { } context)
        {
            Save(_set.WithContext(context));
        }
    }

    private void OnLocationChanged(object? sender, LocationChangedEventArgs e) => Save(_set.WithPath(CurrentPath()));

    private string CurrentPath() => "/" + _navigation.ToBaseRelativePath(_navigation.Uri);

    private void Save(ClusterTabSet set)
    {
        if (set == _set)
        {
            return;
        }

        _set = set;
        _settings.Update(s => s with { ClusterTabs = set.Tabs, ActiveClusterTab = set.Active });
        Raise();
    }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    public void Dispose()
    {
        _client.ContextChanged -= OnContextChanged;
        _navigation.LocationChanged -= OnLocationChanged;
    }
}
