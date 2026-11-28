using k8s;
using KubePilot.Api;

namespace KubePilot.Clusters;

/// <summary>
/// A live connection to one kubeconfig context.
/// </summary>
public interface IClusterConnection
{
    KubeContext Context { get; }
    KubernetesClientConfiguration Configuration { get; }
    IKubernetes Client { get; }

    /// <summary>Raw REST access over the same connection, for generic list/watch of any resource type.</summary>
    IKubeApi Api { get; }
}

/// <summary>
/// Owns the kubeconfig and one client per context, so several clusters can be connected at once.
/// Connections are created on first use and shared by everything that asks for the same context.
/// </summary>
public interface IClusterManager
{
    /// <summary>The kubeconfig files that are searched, in merge order.</summary>
    IReadOnlyList<string> KubeConfigPaths { get; }

    /// <summary>The result of the most recent load (files used, errors, merged configuration).</summary>
    KubeConfigLoadResult LastLoad { get; }

    IReadOnlyList<KubeContext> Contexts { get; }

    /// <summary>The kubeconfig's current-context, if it names a known context.</summary>
    string? CurrentContextName { get; }

    /// <summary>The connections that have been opened so far.</summary>
    IReadOnlyCollection<IClusterConnection> Connections { get; }

    /// <summary>Raised after <see cref="Reload"/> when the set of contexts or their definitions changed.</summary>
    event EventHandler? ContextsChanged;

    /// <summary>
    /// Re-reads the kubeconfig files. Connections whose context is unchanged are kept; connections whose
    /// context was removed or redefined (server, user, credentials...) are closed.
    /// </summary>
    void Reload();

    /// <summary>Gets (opening if needed) the connection for a context.</summary>
    /// <exception cref="KeyNotFoundException">No context with that name exists.</exception>
    IClusterConnection GetConnection(string contextName);

    bool TryGetConnection(string contextName, out IClusterConnection? connection);

    /// <summary>Closes the connection for a context, if one is open.</summary>
    bool Disconnect(string contextName);
}
