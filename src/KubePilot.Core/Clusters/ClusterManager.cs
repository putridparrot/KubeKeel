using System.Text.Json;
using k8s;
using k8s.KubeConfigModels;
using KubePilot.Api;

namespace KubePilot.Clusters;

public sealed class ClusterManager : IClusterManager, IDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Connection> _connections = new(StringComparer.Ordinal);
    private KubeConfigLoadResult _lastLoad;
    private Dictionary<string, string> _fingerprints = new(StringComparer.Ordinal);

    /// <param name="kubeConfigPaths">The kubeconfig files to merge; defaults to KUBECONFIG or ~/.kube/config.</param>
    public ClusterManager(IReadOnlyList<string>? kubeConfigPaths = null)
    {
        KubeConfigPaths = kubeConfigPaths ?? KubeConfigLoader.DefaultPaths();
        _lastLoad = KubeConfigLoader.Load(KubeConfigPaths);
        _fingerprints = Fingerprint(_lastLoad);
    }

    public IReadOnlyList<string> KubeConfigPaths { get; }

    public KubeConfigLoadResult LastLoad
    {
        get { lock (_lock) { return _lastLoad; } }
    }

    public IReadOnlyList<KubeContext> Contexts => LastLoad.Contexts;

    public string? CurrentContextName
    {
        get
        {
            var load = LastLoad;
            var current = load.Configuration.CurrentContext;
            return load.Contexts.Any(c => c.Name == current) ? current : null;
        }
    }

    public IReadOnlyCollection<IClusterConnection> Connections
    {
        get { lock (_lock) { return _connections.Values.ToList<IClusterConnection>(); } }
    }

    public event EventHandler? ContextsChanged;

    public void Reload()
    {
        var load = KubeConfigLoader.Load(KubeConfigPaths);
        var fingerprints = Fingerprint(load);
        bool changed;

        lock (_lock)
        {
            changed = !_fingerprints.OrderBy(p => p.Key).SequenceEqual(fingerprints.OrderBy(p => p.Key));

            foreach (var name in _connections.Keys.ToList())
            {
                if (_fingerprints.GetValueOrDefault(name) != fingerprints.GetValueOrDefault(name))
                {
                    _connections[name].Dispose();
                    _connections.Remove(name);
                }
            }

            _lastLoad = load;
            _fingerprints = fingerprints;
        }

        if (changed)
        {
            ContextsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public IClusterConnection GetConnection(string contextName)
    {
        lock (_lock)
        {
            if (_connections.TryGetValue(contextName, out var existing))
            {
                return existing;
            }

            var context = _lastLoad.Contexts.FirstOrDefault(c => c.Name == contextName)
                ?? throw new KeyNotFoundException($"No kubeconfig context named '{contextName}'.");

            var configuration = KubernetesClientConfiguration.BuildConfigFromConfigObject(_lastLoad.Configuration, contextName);
            var connection = new Connection(context, configuration);
            _connections[contextName] = connection;
            return connection;
        }
    }

    public bool TryGetConnection(string contextName, out IClusterConnection? connection)
    {
        try
        {
            connection = GetConnection(contextName);
            return true;
        }
        catch (KeyNotFoundException)
        {
            connection = null;
            return false;
        }
    }

    public bool Disconnect(string contextName)
    {
        lock (_lock)
        {
            if (_connections.Remove(contextName, out var connection))
            {
                connection.Dispose();
                return true;
            }

            return false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var connection in _connections.Values)
            {
                connection.Dispose();
            }

            _connections.Clear();
        }
    }

    // A context's "identity" for change detection: the context entry plus the cluster and user it
    // points at, so rotating a token or changing a server URL reconnects, and anything else doesn't.
    private static Dictionary<string, string> Fingerprint(KubeConfigLoadResult load)
    {
        var config = load.Configuration;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var context in config.Contexts ?? [])
        {
            if (context.Name is null)
            {
                continue;
            }

            var cluster = (config.Clusters ?? []).FirstOrDefault(c => c.Name == context.ContextDetails?.Cluster);
            var user = (config.Users ?? []).FirstOrDefault(u => u.Name == context.ContextDetails?.User);
            result[context.Name] = JsonSerializer.Serialize(new FingerprintParts(context, cluster, user));
        }

        return result;
    }

    private sealed record FingerprintParts(Context Context, Cluster? Cluster, User? User);

    private sealed class Connection(KubeContext context, KubernetesClientConfiguration configuration)
        : IClusterConnection, IDisposable
    {
        private readonly Kubernetes _client = new(configuration);
        private KubeApi? _api;

        public KubeContext Context { get; } = context;
        public KubernetesClientConfiguration Configuration { get; } = configuration;
        public IKubernetes Client => _client;
        public IKubeApi Api => _api ??= new KubeApi(_client);

        public void Dispose() => _client.Dispose();
    }
}
