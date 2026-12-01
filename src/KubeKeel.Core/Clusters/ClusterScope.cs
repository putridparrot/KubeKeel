namespace KubeKeel.Clusters;

/// <summary>
/// A place to look: a context and a namespace in it (null for all its namespaces). The Logs page and the resource
/// lists take several of these to show one timeline, or one list, across namespaces and clusters.
/// </summary>
public sealed record ClusterScope(string Context, string? Namespace)
{
    /// <summary>"dev / apps", or "dev / all namespaces".</summary>
    public string Label => $"{Context} / {Namespace ?? "all namespaces"}";

    /// <summary>
    /// The scopes with repeats and ones already covered removed: a context's "all namespaces" covers its single
    /// namespaces. Order is kept.
    /// </summary>
    public static IReadOnlyList<ClusterScope> Normalise(IEnumerable<ClusterScope> scopes)
    {
        var list = scopes.Distinct().ToList();
        var whole = list.Where(s => s.Namespace is null).Select(s => s.Context).ToHashSet(StringComparer.Ordinal);
        return list.Where(s => s.Namespace is null || !whole.Contains(s.Context)).ToList();
    }

    /// <summary>
    /// The scopes to list a cluster-wide type (Nodes, say) in: one per context, as namespaces don't apply.
    /// </summary>
    public static IReadOnlyList<ClusterScope> ForClusterWide(IEnumerable<ClusterScope> scopes) =>
        scopes.Select(s => s.Context).Distinct(StringComparer.Ordinal).Select(c => new ClusterScope(c, null)).ToList();

    /// <summary>
    /// Where to look: the <paramref name="picked"/> scopes whose context still exists, else (none picked) the header's
    /// context and namespace. Empty when there's nowhere to look.
    /// </summary>
    public static IReadOnlyList<ClusterScope> Resolve(IReadOnlyList<ClusterScope> picked, string? headerContext, string? headerNamespace,
        IEnumerable<string> contexts)
    {
        if (picked.Count == 0)
        {
            return string.IsNullOrEmpty(headerContext) ? [] : [new ClusterScope(headerContext, string.IsNullOrEmpty(headerNamespace) ? null : headerNamespace)];
        }

        var known = contexts.ToHashSet(StringComparer.Ordinal);
        return Normalise(picked.Where(s => known.Contains(s.Context)));
    }

    /// <summary>True when an object in <paramref name="context"/>/<paramref name="ns"/> is in this scope.</summary>
    public bool Contains(string context, string? ns) => Context == context && (Namespace is null || Namespace == ns);
}

/// <summary>A cluster tab: a context, and the page it was last on (an app path, e.g. "/r/apps/v1/deployments").</summary>
public sealed record ClusterTab(string Context, string? Path = null);
