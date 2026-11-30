using KubeKeel.Clusters;
using KubeKeel.Settings;

namespace KubeKeel.Services;

/// <summary>
/// Keeps the cluster list in step with the kubeconfig files: the user's own, the folders picked to watch, and
/// KubeKeel's own folder. A change there reloads (contexts that changed reconnect; the rest stay as they are), and
/// so does picking or dropping a folder.
/// </summary>
public sealed class KubeConfigWatchService(IClusterManager clusters, ISettingsService settings) : IDisposable
{
    private readonly Lock _lock = new();
    private KubeConfigWatcher? _watcher;
    private IReadOnlyList<string> _folders = [];
    private bool _started;

    public void Start()
    {
        lock (_lock)
        {
            if (_started)
            {
                return;
            }

            _started = true;
            _folders = settings.Current.KubeConfigFolders;
        }

        settings.Changed += OnSettingsChanged;
        Rewatch();
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        lock (_lock)
        {
            if (_folders.SequenceEqual(settings.Current.KubeConfigFolders))
            {
                return;
            }

            _folders = settings.Current.KubeConfigFolders;
        }

        clusters.Reload(); // a folder picked or dropped: its contexts come or go now
        Rewatch();
    }

    private void Rewatch()
    {
        // KubeKeel's own folder is created now if need be, so a file copied in by hand is seen too
        if (clusters.KubeConfigFolder is { } own)
        {
            try
            {
                Directory.CreateDirectory(own);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        var folders = clusters.WatchedFolders.Concat(clusters.KubeConfigFolder is { } folder ? [folder] : []).ToList();
        var watcher = new KubeConfigWatcher(clusters.UserKubeConfigPaths, folders, clusters.Reload);

        KubeConfigWatcher? old;
        lock (_lock)
        {
            old = _watcher;
            _watcher = watcher;
        }

        old?.Dispose();
    }

    public void Dispose()
    {
        settings.Changed -= OnSettingsChanged;
        lock (_lock)
        {
            _watcher?.Dispose();
            _watcher = null;
        }
    }
}
