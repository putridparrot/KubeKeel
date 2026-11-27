using k8s.Models;
using PutridParrot.Results;

namespace KubePilot.Services;

/// <summary>
/// The "active" context and namespace the UI is working in, plus the few typed calls that aren't
/// generic list/watch (resource lists go through IResourceWatcherPool).
/// </summary>
public interface IKubernetesClientService
{
    /// <summary>Makes a kubeconfig context the active one, optionally with a default namespace.</summary>
    /// <exception cref="KeyNotFoundException">No context with that name exists.</exception>
    void UseContext(string contextName, string? ns = null);
    string GetCurrentContext();

    /// <summary>Raised after <see cref="UseContext"/> changes the active context or namespace.</summary>
    event EventHandler? ContextChanged;

    void SetNamespace(string? ns = null);
    string GetCurrentNamespace();

    /// <summary>The active context's namespace names, prefixed with "" (all namespaces).</summary>
    Task<string[]> GetNamespaceNamesAsync();

    /// <summary>Lists namespaces of the active context, or of <paramref name="contextName"/> when given.</summary>
    Task<IResult<V1NamespaceList>> GetNamespacesAsync(string? contextName = null);

    Task<string> GetPodLogsAsync(string nameSpace, string podName);
}
