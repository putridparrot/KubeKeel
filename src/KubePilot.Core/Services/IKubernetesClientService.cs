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

    /// <summary>Raised when the active namespace changes (by <see cref="SetNamespace"/> or <see cref="UseContext"/>).</summary>
    event EventHandler? NamespaceChanged;

    /// <summary>Sets the namespace every view filters to; null or "" means all namespaces.</summary>
    void SetNamespace(string? ns = null);
    string GetCurrentNamespace();

    /// <summary>
    /// The namespace a context uses when it's (next) active: the one last chosen with it (kept between runs when the
    /// service has settings), else its kubeconfig default. "" means all namespaces.
    /// </summary>
    string GetNamespaceFor(string contextName);

    /// <summary>
    /// Sets the namespace a context uses: for the active context it applies now (raising <see cref="NamespaceChanged"/>);
    /// for another it's remembered for when that context is used.
    /// </summary>
    void SetNamespaceFor(string contextName, string? ns);

    /// <summary>The active context's namespace names, prefixed with "" (all namespaces).</summary>
    Task<string[]> GetNamespaceNamesAsync();

    /// <summary>Lists namespaces of the active context, or of <paramref name="contextName"/> when given.</summary>
    Task<IResult<V1NamespaceList>> GetNamespacesAsync(string? contextName = null);
}
