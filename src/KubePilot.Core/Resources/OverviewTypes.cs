using KubePilot.Metrics;

namespace KubePilot.Resources;

/// <summary>
/// The resource types the overview page watches, as a cluster serves them (null when it doesn't), and in which
/// namespace it watches each. One definition shared by the page and by startup preloading, so the preloaded
/// watchers are exactly the ones the page then picks up from the pool.
/// </summary>
public sealed record OverviewTypes(
    ResourceType? Nodes,
    ResourceType? Pods,
    ResourceType? Deployments,
    ResourceType? StatefulSets,
    ResourceType? DaemonSets,
    ResourceType? Events,
    ResourceType? NodeMetrics,
    ResourceType? PodMetrics,
    ResourceType? Services,
    ResourceType? Claims)
{
    public static OverviewTypes From(DiscoveryResult discovery) => new(
        Nodes: discovery.Find("core", "v1", "nodes"),
        Pods: discovery.Find("core", "v1", "pods"),
        Deployments: discovery.FindKind("apps/v1", "Deployment"),
        StatefulSets: discovery.FindKind("apps/v1", "StatefulSet"),
        DaemonSets: discovery.FindKind("apps/v1", "DaemonSet"),
        Events: discovery.Find("core", "v1", "events"),
        NodeMetrics: discovery.Types.FirstOrDefault(t => t.Group == ResourceMetrics.Group && t.Plural == "nodes" && t.CanList),
        PodMetrics: discovery.Types.FirstOrDefault(t => t.Group == ResourceMetrics.Group && t.Plural == "pods" && t.CanList),
        Services: discovery.Find("core", "v1", "services"),
        Claims: discovery.Find("core", "v1", "persistentvolumeclaims"));

    /// <summary>
    /// Where usage comes from: with all namespaces, node metrics (which include what runs outside pods); with one
    /// namespace, that namespace's pod metrics.
    /// </summary>
    public ResourceType? Metrics(string? ns) => ns is null ? NodeMetrics : PodMetrics;

    /// <summary>
    /// What the overview watches for a namespace (null: all), each with the namespace to watch it in: nodes are
    /// cluster-wide, everything else follows the namespace. Only types the cluster lets us list.
    /// </summary>
    public IEnumerable<(ResourceType Type, string? Namespace)> Watches(string? ns)
    {
        if (Nodes is { CanList: true } nodes)
        {
            yield return (nodes, null);
        }

        foreach (var type in new[] { Pods, Deployments, StatefulSets, DaemonSets, Events, Metrics(ns), Services, Claims })
        {
            if (type is { CanList: true })
            {
                yield return (type, type.Namespaced ? ns : null);
            }
        }
    }
}
