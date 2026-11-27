using k8s;
using k8s.Autorest;
using k8s.Models;
using KubePilot.Clusters;
using PutridParrot.Results;

namespace KubePilot.Services;

/// <summary>
/// Tracks the "active" context/namespace for the UI. Connections themselves are owned and shared by
/// <see cref="IClusterManager"/>; switching context or namespace here never rebuilds a client.
/// </summary>
public class KubernetesClientService : IKubernetesClientService
{
    private readonly IClusterManager _clusterManager;
    private string? _contextName;
    private string? _namespace;

    public KubernetesClientService(IClusterManager clusterManager)
    {
        _clusterManager = clusterManager;
        _contextName = clusterManager.CurrentContextName;
        _namespace = Contexts().FirstOrDefault(c => c.Name == _contextName)?.Namespace;
    }

    public event EventHandler? ContextChanged;

    public void UseContext(string contextName, string? ns = null)
    {
        if (Contexts().All(c => c.Name != contextName))
        {
            throw new KeyNotFoundException($"No kubeconfig context named '{contextName}'.");
        }

        var changed = _contextName != contextName || _namespace != NullIfEmpty(ns);
        _contextName = contextName;
        _namespace = NullIfEmpty(ns);

        if (changed)
        {
            ContextChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetNamespace(string? ns = null) => _namespace = NullIfEmpty(ns);

    public string GetCurrentContext() => _contextName ?? string.Empty;
    public string GetCurrentNamespace() => _namespace ?? string.Empty;

    private IReadOnlyList<KubeContext> Contexts() => _clusterManager.Contexts;

    /// <summary>The client for the active context, or null when there is no usable context.</summary>
    private IKubernetes? Client => ClientFor(_contextName);

    private IKubernetes? ClientFor(string? contextName) =>
        contextName is not null && _clusterManager.TryGetConnection(contextName, out var connection)
            ? connection!.Client
            : null;

    private IKubernetes RequireClient() =>
        Client ?? throw new InvalidOperationException("No Kubernetes context is selected.");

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
        return await GetOrDefault(contextName is null ? Client : ClientFor(contextName),
            k => k.CoreV1.ListNamespaceAsync(), () => new V1NamespaceList { Items = [] });
    }

    public async Task<string> GetPodLogsAsync(string nameSpace, string podName)
    {
        var stream = await RequireClient().CoreV1.ReadNamespacedPodLogAsync(
            name: podName, nameSpace,
            follow: false,
            tailLines: 100);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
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
