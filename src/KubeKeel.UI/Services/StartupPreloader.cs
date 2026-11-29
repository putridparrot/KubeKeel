using KubeKeel.Clusters;
using KubeKeel.Resources;
using KubeKeel.Settings;

namespace KubeKeel.Services;

/// <summary>
/// Loads what the first screen needs while the splash is showing, so it's already there when the splash goes: the
/// kubeconfig, the active cluster's resource types (the nav) and the overview's watchers (the page the app opens
/// on). The host starts it as soon as the process starts, in parallel with the web view and Blazor booting.
/// </summary>
public sealed class StartupPreloader(IClusterManager clusters, IApiDiscovery discovery, IResourceWatcherPool watchers, ISettingsService settings)
{
    /// <summary>The longest the splash waits for the cluster: an unreachable one shows the app with its own spinners.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(4);

    private readonly object _lock = new();
    private Task? _ready;

    /// <summary>Starts preloading (once; later calls return the same task). Never faults.</summary>
    public Task Start()
    {
        lock (_lock)
        {
            return _ready ??= Task.Run(PreloadAsync);
        }
    }

    /// <summary>Waits for the preload, or <see cref="MaxWait"/>, whichever comes first.</summary>
    public async Task WaitAsync()
    {
        try
        {
            await Start().WaitAsync(MaxWait);
        }
        catch (TimeoutException)
        {
            // carry on: the views show their own progress for whatever's still loading
        }
    }

    private async Task PreloadAsync()
    {
        try
        {
            // reading the kubeconfig happens here, off the UI thread, on first use
            // the context and namespace the app will open in (the last used, from settings, else the kubeconfig's)
            var active = new KubernetesClientService(clusters, settings);
            var context = active.GetCurrentContext();
            if (string.IsNullOrEmpty(context) || clusters.Contexts.All(c => c.Name != context))
            {
                return; // the app opens on Clusters: nothing cluster-specific to load
            }

            // discovery is cached per context, so the nav's own request picks this one up
            var types = OverviewTypes.From(await discovery.GetAsync(context));

            var ns = active.GetCurrentNamespace();
            ns = string.IsNullOrEmpty(ns) ? null : ns;

            // Start the overview's watchers and wait for their first list. Released straight after: the pool keeps an
            // unused watcher running for a while, and the overview acquires these same ones (OverviewTypes.Watches).
            var leases = types.Watches(ns).Select(w => watchers.Acquire(context, w.Type, w.Namespace)).ToList();
            try
            {
                await Task.WhenAll(leases.Select(l => FirstListAsync(l.Watcher))).WaitAsync(MaxWait);
            }
            finally
            {
                leases.ForEach(l => l.Dispose());
            }
        }
        catch (Exception)
        {
            // the views load (and report errors) for themselves
        }
    }

    // done once the watcher has listed (synced) or failed to (reconnecting): either way there's something to show
    private static Task FirstListAsync(ResourceWatcher watcher)
    {
        var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(object? sender, EventArgs e)
        {
            if (watcher.Status != WatcherStatus.Starting)
            {
                listed.TrySetResult();
            }
        }

        watcher.Changed += Check;
        Check(null, EventArgs.Empty);
        return listed.Task.ContinueWith(_ => watcher.Changed -= Check, TaskScheduler.Default);
    }
}
