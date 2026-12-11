using KubeKeel.Resources;

namespace KubeKeel.Services;

/// <summary>
/// One context's namespaces, live: a namespaces watcher from the pool, so the header's picker and the Clusters page
/// share the same one and can't disagree (and a namespace added in the cluster shows in both). Listing can fail: not
/// allowed (403), when the user may still type a namespace, or not signed in (401, a cloud login or sign-in profile
/// that needs signing in), which the watcher retries now and then, so signing in brings the list back by itself.
/// </summary>
public sealed class NamespaceList : IDisposable
{
    private WatcherLease? _lease;
    private string? _error;
    private bool _disposed;

    private NamespaceList(string context) => Context = context;

    public string Context { get; }

    /// <summary>Raised (on a background thread) when the names or the error change.</summary>
    public event EventHandler? Changed;

    /// <summary>Starts watching <paramref name="context"/>'s namespaces. Never throws: a failure is <see cref="Error"/>.</summary>
    public static async Task<NamespaceList> OpenAsync(IResourceWatcherPool pool, IApiDiscovery discovery, string context)
    {
        var list = new NamespaceList(context);
        try
        {
            if ((await discovery.GetAsync(context)).Find("core", "v1", "namespaces") is not { } type)
            {
                list._error = "this cluster doesn't serve namespaces";
            }
            else if (!list._disposed)
            {
                list._lease = pool.Acquire(context, type);
                list._lease.Watcher.Changed += list.OnWatcherChanged;
            }
        }
        catch (Exception e)
        {
            list._error = e.Message; // discovery itself couldn't sign in or reach the cluster
        }

        return list;
    }

    private ResourceWatcher? Watcher => _lease?.Watcher;

    /// <summary>The namespaces listed so far, sorted.</summary>
    public IReadOnlyList<string> Names =>
        Watcher?.Snapshot().Select(n => n.Name).Order(StringComparer.OrdinalIgnoreCase).ToList() ?? [];

    /// <summary>The cluster's namespaces have been listed: a name not in <see cref="Names"/> isn't there.</summary>
    public bool Listed => Watcher is { Status: WatcherStatus.Synced };

    /// <summary>Why they couldn't be listed (with nothing listed before), or null.</summary>
    public string? Error => Watcher is { } w
        ? w.Status is WatcherStatus.Denied or WatcherStatus.Reconnecting && w.Snapshot().Count == 0 ? w.LastError : null
        : _error;

    /// <summary>Listing failed because the cluster couldn't be signed in to, not because it isn't allowed.</summary>
    public bool NotSignedIn => Watcher is { Status: WatcherStatus.Denied, NotSignedIn: true };

    /// <summary>Whether a namespace is in the cluster: null when that isn't known (not listed, or not allowed to).</summary>
    public bool? Exists(string? ns) => ns is null ? true : Listed ? Names.Contains(ns, StringComparer.Ordinal) : null;

    /// <summary>The names to offer: the cluster's, plus <paramref name="current"/> (typed, or since deleted) so it can still show.</summary>
    public IReadOnlyList<string> NamesWith(string? current) =>
        current is null || Names.Contains(current, StringComparer.Ordinal)
            ? Names
            : [.. Names.Append(current).Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Lists again now (after signing in, say) rather than at the next retry.</summary>
    public void Retry() => Watcher?.Resync();

    private void OnWatcherChanged(object? sender, EventArgs e) => Changed?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        _disposed = true;
        if (_lease is not null)
        {
            _lease.Watcher.Changed -= OnWatcherChanged;
            _lease.Dispose();
            _lease = null;
        }
    }
}
