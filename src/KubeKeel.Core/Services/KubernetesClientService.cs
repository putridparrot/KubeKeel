using k8s;
using k8s.Autorest;
using k8s.Models;
using KubeKeel.Clusters;
using KubeKeel.Settings;
using PutridParrot.Results;

namespace KubeKeel.Services;

/// <summary>
/// Tracks the "active" context/namespace for the UI. Connections themselves are owned and shared by
/// <see cref="IClusterManager"/>; switching context or namespace here never rebuilds a client.
/// </summary>
public class KubernetesClientService : IKubernetesClientService
{
    private readonly IClusterManager _clusterManager;
    private readonly ISettingsService? _settings;
    private string? _contextName;
    private string? _namespace;

    /// <param name="settings">Where each context's namespace is kept between runs; without it, only for this session.</param>
    public KubernetesClientService(IClusterManager clusterManager, ISettingsService? settings = null)
    {
        _clusterManager = clusterManager;
        _settings = settings;
        foreach (var (context, ns) in settings?.Current.Namespaces ?? new Dictionary<string, string>())
        {
            _remembered[context] = NullIfEmpty(ns);
        }

        // the context last used in the app, else the kubeconfig's current-context (which the app never changes)
        var last = settings?.Current.LastContext;
        _contextName = !string.IsNullOrEmpty(last) && Contexts().Any(c => c.Name == last)
            ? last
            : clusterManager.CurrentContextName;
        _namespace = _contextName is null ? null : NullIfEmpty(GetNamespaceFor(_contextName));
    }

    public event EventHandler? ContextChanged;
    public event EventHandler? NamespaceChanged;

    public void UseContext(string contextName, string? ns = null)
    {
        if (Contexts().All(c => c.Name != contextName))
        {
            throw new KeyNotFoundException($"No kubeconfig context named '{contextName}'.");
        }

        var namespaceChanged = _namespace != NullIfEmpty(ns);
        var changed = _contextName != contextName || namespaceChanged;
        _contextName = contextName;
        _namespace = NullIfEmpty(ns);
        Remember();
        _settings?.Update(s => s with { LastContext = contextName });

        if (changed)
        {
            ContextChanged?.Invoke(this, EventArgs.Empty);
        }

        if (namespaceChanged)
        {
            NamespaceChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetNamespace(string? ns = null)
    {
        var value = NullIfEmpty(ns);
        if (value != _namespace)
        {
            _namespace = value;
            Remember();
            NamespaceChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string GetCurrentContext() => _contextName ?? string.Empty;
    public string GetCurrentNamespace() => _namespace ?? string.Empty;

    public string GetNamespaceFor(string contextName)
    {
        lock (_remembered)
        {
            if (_remembered.TryGetValue(contextName, out var ns))
            {
                return ns ?? string.Empty;
            }
        }

        return Contexts().FirstOrDefault(c => c.Name == contextName)?.Namespace ?? string.Empty;
    }

    public void SetNamespaceFor(string contextName, string? ns)
    {
        if (contextName == _contextName)
        {
            SetNamespace(ns); // the active context: every view (and the header) follows
            return;
        }

        Remember(contextName, NullIfEmpty(ns));
    }

    // each context keeps the namespace last used with it ("all namespaces" included), so switching back restores it;
    // with settings, that survives restarts too
    private readonly Dictionary<string, string?> _remembered = new(StringComparer.Ordinal);

    private void Remember()
    {
        if (_contextName is not null)
        {
            Remember(_contextName, _namespace);
        }
    }

    private void Remember(string contextName, string? ns)
    {
        Dictionary<string, string> snapshot;
        lock (_remembered)
        {
            if (_remembered.TryGetValue(contextName, out var current) && current == ns)
            {
                return;
            }

            _remembered[contextName] = ns;
            snapshot = _remembered.ToDictionary(p => p.Key, p => p.Value ?? string.Empty, StringComparer.Ordinal);
        }

        _settings?.Update(s => s with { Namespaces = snapshot });
    }

    private IReadOnlyList<KubeContext> Contexts() => _clusterManager.Contexts;

    /// <summary>The client for the active context, or null when there is no usable context.</summary>
    private IKubernetes? Client => ClientFor(_contextName);

    private IKubernetes? ClientFor(string? contextName) =>
        contextName is not null && _clusterManager.TryGetConnection(contextName, out var connection)
            ? connection!.Client
            : null;

    public async Task<string[]> GetNamespaceNamesAsync()
    {
        var namespaces = await GetNamespacesAsync();
        if (namespaces.IsSuccess())
        {
            var ns = namespaces.Value.Items.Select(s => s.Metadata.Name).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            return [string.Empty, .. ns];
        }

        return [];
    }

    public async Task<IResult<V1NamespaceList>> GetNamespacesAsync(string? contextName = null)
    {
        // the client is resolved off the caller's (often the UI's) thread: opening a connection can be slow
        var name = contextName ?? _contextName;
        IKubernetes? client;
        try
        {
            client = await Task.Run(() => ClientFor(name));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // opening the connection can fail too (a credential plugin that isn't signed in): a failure, not a crash
            return Result.Failure(new V1NamespaceList { Items = [] }, e.Message);
        }

        return await GetOrDefault(client, k => k.CoreV1.ListNamespaceAsync(), () => new V1NamespaceList { Items = [] });
    }

    private static async Task<IResult<T>> GetOrDefault<T>(IKubernetes? k, Func<IKubernetes, Task<T>> getter, Func<T> defaultResult)
    {
        if (k == null)
        {
            return Result.Failure(defaultResult(), "Kubernetes client is not initialized.");
        }

        try
        {
            return Result.Success(await getter(k));
        }
        catch (HttpOperationException e)
        {
            return Result.Failure(defaultResult(), $"Error - {e.Response.ReasonPhrase}");
        }
        catch (Exception e)
        {
            return Result.Failure(defaultResult(), e.Message);
        }
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
