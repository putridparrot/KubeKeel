namespace KubeKeel.Clusters;

/// <summary>
/// Calls back when kubeconfig files change: the user's own (so a context added by <c>az aks get-credentials</c>, kind
/// or minikube appears without a refresh), the folders picked to watch, and KubeKeel's own folder. Changes come in
/// bursts (an editor's save is several events), so the callback runs once things have been quiet for a moment.
/// </summary>
public sealed class KubeConfigWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Action _changed;
    private readonly TimeSpan _quiet;
    private readonly Lock _lock = new();
    private Timer? _timer;
    private bool _disposed;

    /// <param name="files">Files to watch (their folder is watched for just that name; it may not exist yet).</param>
    /// <param name="folders">Folders to watch, every file in them (not subfolders).</param>
    /// <param name="changed">Called (on a thread-pool thread) after changes, once they've stopped for <paramref name="quiet"/>.</param>
    public KubeConfigWatcher(IEnumerable<string> files, IEnumerable<string> folders, Action changed, TimeSpan? quiet = null)
    {
        _changed = changed;
        _quiet = quiet ?? TimeSpan.FromMilliseconds(500);

        foreach (var file in files.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            Watch(Path.GetDirectoryName(file), Path.GetFileName(file));
        }

        foreach (var folder in folders.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            Watch(folder, "*");
        }
    }

    /// <summary>How many folders are being watched (ones that don't exist are skipped).</summary>
    public int Count => _watchers.Count;

    private void Watch(string? folder, string filter)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(folder, filter)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
            };
            watcher.Changed += OnEvent;
            watcher.Created += OnEvent;
            watcher.Deleted += OnEvent;
            watcher.Renamed += OnEvent;
            watcher.Error += (_, _) => Schedule(); // the buffer overflowed: something changed, read everything again
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // can't watch it (a network share, too many watches...): a refresh still picks changes up
        }
    }

    private void OnEvent(object sender, FileSystemEventArgs e)
    {
        // a temporary file (KubeKeel's own writes, an editor's swap file) isn't a change yet
        if (e.Name is { } name && (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".swp", StringComparison.OrdinalIgnoreCase)
                                   || name.EndsWith('~') || name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        Schedule();
    }

    private void Schedule()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _timer ??= new Timer(_ => Fire());
            _timer.Change(_quiet, Timeout.InfiniteTimeSpan); // each event pushes it back: one call per burst
        }
    }

    private void Fire()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
        }

        try
        {
            _changed();
        }
        catch (Exception)
        {
            // a reload that fails (a half-written file) is retried by the next change or a refresh
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _timer?.Dispose();
        }

        foreach (var watcher in _watchers)
        {
            watcher.Dispose();
        }

        _watchers.Clear();
    }
}
