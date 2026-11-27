using KubePilot.Api;
using KubePilot.Clusters;

namespace KubePilot.Resources;

public interface IResourceWatcherPool
{
    /// <summary>
    /// Gets a running watcher for (context, type, namespace), shared with anyone else watching the same
    /// thing. Dispose the lease when done; the watcher stops once the last lease is released (after a
    /// short linger, so navigating back is instant).
    /// </summary>
    WatcherLease Acquire(string contextName, ResourceType type, string? ns = null);
}

public sealed class WatcherLease : IDisposable
{
    private readonly Action _release;
    private int _disposed;

    internal WatcherLease(ResourceWatcher watcher, Action release)
    {
        Watcher = watcher;
        _release = release;
    }

    public ResourceWatcher Watcher { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _release();
        }
    }
}

public sealed class ResourceWatcherPool : IResourceWatcherPool, IAsyncDisposable
{
    private readonly Func<string, IKubeApi> _apiFor;
    private readonly TimeSpan _linger;
    private readonly Func<int, TimeSpan>? _backoff;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public ResourceWatcherPool(IClusterManager clusterManager)
        : this(context => clusterManager.GetConnection(context).Api)
    {
    }

    /// <param name="apiFor">Resolves the API for a context name.</param>
    /// <param name="linger">How long an unused watcher keeps running before it's stopped (default 30s).</param>
    /// <param name="backoff">Retry backoff passed to each watcher (see <see cref="ResourceWatcher"/>).</param>
    /// <param name="pollInterval">Re-list interval for types that can't be watched.</param>
    public ResourceWatcherPool(Func<string, IKubeApi> apiFor, TimeSpan? linger = null, Func<int, TimeSpan>? backoff = null,
        TimeSpan? pollInterval = null)
    {
        _apiFor = apiFor;
        _linger = linger ?? TimeSpan.FromSeconds(30);
        _backoff = backoff;
        _pollInterval = pollInterval;
    }

    private readonly TimeSpan? _pollInterval;

    /// <summary>The number of watchers currently running (including lingering ones).</summary>
    public int Count
    {
        get { lock (_lock) { return _entries.Count; } }
    }

    public WatcherLease Acquire(string contextName, ResourceType type, string? ns = null)
    {
        var scopedNamespace = type.Namespaced && !string.IsNullOrEmpty(ns) ? ns : null;
        var key = $"{contextName}|{type.GroupVersion}|{type.Plural}|{scopedNamespace}";

        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                var watcher = new ResourceWatcher(() => _apiFor(contextName), type, scopedNamespace, _backoff, pollInterval: _pollInterval);
                entry = new Entry(watcher);
                _entries[key] = entry;
                watcher.Start();
            }

            entry.Leases++;
            entry.Generation++; // invalidates any pending linger-stop
            return new WatcherLease(entry.Watcher, () => Release(key));
        }
    }

    private void Release(string key)
    {
        long generation;
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var entry) || --entry.Leases > 0)
            {
                return;
            }

            if (_linger <= TimeSpan.Zero)
            {
                _entries.Remove(key);
                _ = entry.Watcher.DisposeAsync().AsTask();
                return;
            }

            generation = entry.Generation;
        }

        _ = StopAfterLingerAsync(key, generation);
    }

    private async Task StopAfterLingerAsync(string key, long generation)
    {
        await Task.Delay(_linger);

        Entry? stopped = null;
        lock (_lock)
        {
            // only stop if nobody re-acquired it while we waited
            if (_entries.TryGetValue(key, out var entry) && entry.Leases == 0 && entry.Generation == generation)
            {
                _entries.Remove(key);
                stopped = entry;
            }
        }

        if (stopped is not null)
        {
            await stopped.Watcher.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<Entry> entries;
        lock (_lock)
        {
            entries = _entries.Values.ToList();
            _entries.Clear();
        }

        foreach (var entry in entries)
        {
            await entry.Watcher.DisposeAsync();
        }
    }

    private sealed class Entry(ResourceWatcher watcher)
    {
        public ResourceWatcher Watcher { get; } = watcher;
        public int Leases { get; set; }
        public long Generation { get; set; }
    }
}
