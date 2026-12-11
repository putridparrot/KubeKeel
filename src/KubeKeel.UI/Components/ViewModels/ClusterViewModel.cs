using KubeKeel.Clusters;

namespace KubeKeel.Components.ViewModels;

/// <summary>
/// A kubeconfig context row on the Clusters page.
/// </summary>
public class ClusterViewModel(KubeContext context)
{
    public KubeContext Context { get; } = context;

    /// <summary>The namespace to use with this context (starts as the context's default).</summary>
    public string? Namespace { get; set; } = context.Namespace;

    /// <summary>The namespaces available in this context, once loaded ("" = all namespaces).</summary>
    public IList<string>? Namespaces { get; set; }

    /// <summary>Why namespaces couldn't be loaded (e.g. the cluster is unreachable).</summary>
    public string? NamespacesError { get; set; }

    /// <summary>They couldn't be loaded because the cluster couldn't be signed in to (signing in fixes it).</summary>
    public bool NotSignedIn { get; set; }
}
