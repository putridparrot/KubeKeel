namespace KubePilot.Clusters;

/// <summary>
/// A kubeconfig context, flattened for display and lookup.
/// </summary>
/// <param name="Name">The context name (what kubectl calls the context).</param>
/// <param name="ClusterName">The cluster entry the context points at.</param>
/// <param name="Server">The API server URL of that cluster, if the cluster entry exists.</param>
/// <param name="UserName">The user entry the context points at.</param>
/// <param name="Namespace">The context's default namespace, if any.</param>
/// <param name="SourceFile">The kubeconfig file the context was read from.</param>
public sealed record KubeContext(
    string Name,
    string? ClusterName,
    string? Server,
    string? UserName,
    string? Namespace,
    string? SourceFile);
