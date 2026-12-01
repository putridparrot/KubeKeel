using System.Net.Sockets;
using System.Text.Json;
using k8s;
using k8s.KubeConfigModels;
using KubeKeel.Api;

namespace KubeKeel.Clusters;

public sealed class ClusterManager : IClusterManager, IDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Connection> _connections = new(StringComparer.Ordinal);
    private KubeConfigLoadResult _lastLoad;
    private Dictionary<string, string> _fingerprints = new(StringComparer.Ordinal);

    /// <summary>Used when none is given: long enough for a slow VPN, short enough that a missing cluster fails promptly.</summary>
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<TimeSpan> _connectTimeout;
    private readonly Func<string, IKubeApi, IKubeApi> _wrapApi;

    /// <param name="kubeConfigPaths">The kubeconfig files to merge; defaults to KUBECONFIG or ~/.kube/config.</param>
    /// <param name="connectTimeout">
    /// How long to wait to reach an API server, read at each new connection attempt (so a changed setting applies
    /// straight away, to open connections too).
    /// </param>
    /// <param name="wrapApi">Wraps each context's API client (the app guards and logs changes this way).</param>
    /// <param name="kubeConfigFolder">
    /// KubeKeel's own folder of kubeconfig files (clusters added in the app); its files are read after the user's,
    /// and looked for again on each <see cref="Reload"/>.
    /// </param>
    /// <param name="signInProfile">The sign-in profile a context uses (by name), if any; read at each new connection.</param>
    /// <param name="signInFolder">Where profiles keep their CLI configuration (~/.kubekeel/sign-in).</param>
    public ClusterManager(IReadOnlyList<string>? kubeConfigPaths = null, Func<TimeSpan>? connectTimeout = null,
        Func<string, IKubeApi, IKubeApi>? wrapApi = null, string? kubeConfigFolder = null,
        Func<string, string?>? signInProfile = null, string? signInFolder = null,
        Func<IReadOnlyList<string>>? watchedFolders = null)
    {
        _watchedFolders = watchedFolders ?? (() => []);
        _signInProfile = signInProfile ?? (_ => null);
        _signInFolder = signInFolder ?? Path.Combine(Path.GetTempPath(), "kubekeel-sign-in");
        _wrapApi = wrapApi ?? ((_, api) => api);
        _connectTimeout = connectTimeout ?? (() => DefaultConnectTimeout);
        UserKubeConfigPaths = kubeConfigPaths ?? KubeConfigLoader.DefaultPaths();
        KubeConfigFolder = kubeConfigFolder is null ? null : Path.GetFullPath(kubeConfigFolder);
        _lastLoad = KubeConfigLoader.Load(KubeConfigPaths);
        _fingerprints = Fingerprint(_lastLoad);
    }

    /// <summary>The user's own kubeconfig files (KUBECONFIG or ~/.kube/config). KubeKeel never writes these.</summary>
    public IReadOnlyList<string> UserKubeConfigPaths { get; }

    public string? KubeConfigFolder { get; }

    private readonly Func<IReadOnlyList<string>> _watchedFolders;

    public IReadOnlyList<string> WatchedFolders =>
        _watchedFolders().Where(f => !string.IsNullOrWhiteSpace(f)).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // the user's files, then the watched folders' (in the order picked), then KubeKeel's own; a file listed twice
    // (a watched folder holding ~/.kube/config) is read once, where it first appears
    public IReadOnlyList<string> KubeConfigPaths =>
    [
        .. UserKubeConfigPaths
            .Concat(WatchedFolders.SelectMany(KubeConfigLoader.WatchedFolderPaths))
            .Concat(KubeConfigLoader.FolderPaths(KubeConfigFolder))
            .DistinctBy(p => Path.GetFullPath(p), StringComparer.OrdinalIgnoreCase)
    ];

    public string? WatchedFolderOf(KubeContext context) =>
        context.SourceFile is { } file && Path.GetDirectoryName(Path.GetFullPath(file)) is { } folder
            ? WatchedFolders.FirstOrDefault(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase))
            : null;

    public bool IsInKubeConfigFolder(KubeContext context) =>
        KubeConfigFolder is not null && context.SourceFile is { } file
        && string.Equals(Path.GetDirectoryName(Path.GetFullPath(file)), KubeConfigFolder, StringComparison.OrdinalIgnoreCase);

    public KubeConfigLoadResult LastLoad
    {
        get { lock (_lock) { return _lastLoad; } }
    }

    public IReadOnlyList<KubeContext> Contexts => LastLoad.Contexts;

    private readonly Func<string, string?> _signInProfile;
    private readonly string _signInFolder;

    public CloudSignIn SignInKind(string contextName)
    {
        var load = LastLoad;
        var user = load.Contexts.FirstOrDefault(c => c.Name == contextName)?.UserName;
        return SignInProfiles.Kind(CredentialPlugins.For(load.Configuration, user));
    }

    public IReadOnlyDictionary<string, string> SignInEnvironment(string contextName) =>
        // a name that isn't valid (a hand-edited settings file) is ignored: it ends up in paths and commands
        _signInProfile(contextName) is { Length: > 0 } profile && SignInProfiles.Problem(profile) is null
        && SignInKind(contextName) is not CloudSignIn.None and var kind
            ? SignInProfiles.Environment(kind, profile, _signInFolder)
            : new Dictionary<string, string>();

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
        while (true)
        {
            KubeConfigLoadResult load;
            lock (_lock)
            {
                if (_connections.TryGetValue(contextName, out var existing))
                {
                    return existing;
                }

                load = _lastLoad;
            }

            var context = load.Contexts.FirstOrDefault(c => c.Name == contextName)
                ?? throw new KeyNotFoundException($"No kubeconfig context named '{contextName}'.");

            // Built outside the lock: it can be slow (an exec auth plugin), and holding the lock would stall every
            // other context's callers, the UI thread included
            // a credential plugin (kubelogin, aws eks get-token...) runs here: when it fails, say why
            var exec = CredentialPlugins.For(load.Configuration, context.UserName);

            // a sign-in profile: the plugin runs with its CLI configuration (a copy of the config; the file is unchanged)
            var configObject = load.Configuration;
            var environment = SignInEnvironment(contextName);
            if (exec is not null && environment.Count > 0 && context.UserName is { } userName)
            {
                configObject = SignInProfiles.WithEnvironment(load.Configuration, userName, environment);
                exec = CredentialPlugins.For(configObject, userName);
            }

            KubernetesClientConfiguration configuration;
            try
            {
                configuration = KubernetesClientConfiguration.BuildConfigFromConfigObject(configObject, contextName);
            }
            catch (Exception e) when (exec is not null && CredentialPlugins.IsPluginFailure(e))
            {
                throw CredentialPlugins.ExplainAsync(contextName, exec, e).GetAwaiter().GetResult();
            }

            var setup = configuration.FirstMessageHandlerSetup;
            configuration.FirstMessageHandlerSetup = handler =>
            {
                setup?.Invoke(handler);
                LimitConnectTime(handler, _connectTimeout);
            };
            var connection = new Connection(context, configuration, _wrapApi, exec);

            lock (_lock)
            {
                if (_connections.TryGetValue(contextName, out var raced))
                {
                    connection.Dispose(); // another caller opened it meanwhile: share theirs
                    return raced;
                }

                if (ReferenceEquals(load, _lastLoad))
                {
                    _connections[contextName] = connection;
                    return connection;
                }
            }

            connection.Dispose(); // the kubeconfig was reloaded meanwhile: build from the new one
        }
    }

    // A missing or switched-off cluster otherwise takes the OS's TCP timeout (often 20s or more) to fail. This bounds
    // just the connect; requests and watches on a connected cluster keep their own (longer) limits.
    private static void LimitConnectTime(HttpMessageHandler handler, Func<TimeSpan> connectTimeout)
    {
        if (handler is not SocketsHttpHandler sockets)
        {
            return;
        }

        sockets.ConnectCallback = async (context, cancellationToken) =>
        {
            var limit = connectTimeout();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (limit <= TimeSpan.Zero)
            {
                timeout.Cancel(); // CancelAfter(0) still goes through a timer, so a fast connect could beat it
            }
            else
            {
                timeout.CancelAfter(limit);
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                // ConnectAsync may finish a fast (e.g. loopback) connect before it looks at the token
                timeout.Token.ThrowIfCancellationRequested();
                await socket.ConnectAsync(context.DnsEndPoint, timeout.Token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            // our limit ran out: a cancelled connect surfaces as OperationCanceledException or, depending on timing,
            // as a SocketException ("Operation canceled"), so go by the token rather than the exception type
            catch (Exception) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
                throw new TimeoutException(
                    $"Couldn't reach {context.DnsEndPoint.Host}:{context.DnsEndPoint.Port} within {limit.TotalSeconds:0}s (the connect timeout in Settings)");
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };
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

    private sealed class Connection(KubeContext context, KubernetesClientConfiguration configuration, Func<string, IKubeApi, IKubeApi> wrapApi,
        ExternalExecution? exec)
        : IClusterConnection, IDisposable
    {
        private readonly Kubernetes _client = new(configuration);
        private IKubeApi? _api;

        public KubeContext Context { get; } = context;
        public KubernetesClientConfiguration Configuration { get; } = configuration;
        public IKubernetes Client => _client;
        public IKubeApi Api => _api ??= wrapApi(Context.Name,
            exec is null ? new KubeApi(_client) : new SignInExplainingKubeApi(Context.Name, new KubeApi(_client), exec));

        public void Dispose() => _client.Dispose();
    }
}
