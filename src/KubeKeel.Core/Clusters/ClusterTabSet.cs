namespace KubeKeel.Clusters;

/// <summary>
/// The open cluster tabs and which one is showing, like a browser's: the showing tab follows the app (the page
/// it's on, the cluster it's switched to), another tab keeps its own until it's picked again. Immutable: each change
/// gives a new set.
/// </summary>
public sealed record ClusterTabSet(IReadOnlyList<ClusterTab> Tabs, int Active)
{
    public ClusterTab Current => Tabs[Active];

    /// <summary>
    /// The saved tabs made usable: tabs of contexts no longer in the kubeconfig dropped, the index kept in range, and
    /// the showing tab on <paramref name="currentContext"/> (the app starts on its last context, which wins).
    /// </summary>
    public static ClusterTabSet Restore(IReadOnlyList<ClusterTab> saved, int active, string? currentContext, IEnumerable<string> contexts)
    {
        var known = contexts.ToHashSet(StringComparer.Ordinal);
        var tabs = saved.Where(t => known.Contains(t.Context)).ToList();
        if (currentContext is null)
        {
            return tabs.Count == 0 ? new([], 0) : new(tabs, Math.Clamp(active, 0, tabs.Count - 1));
        }

        if (tabs.Count == 0)
        {
            return new([new ClusterTab(currentContext)], 0);
        }

        var index = Math.Clamp(active, 0, tabs.Count - 1);
        if (tabs[index].Context != currentContext)
        {
            // the app opened elsewhere (a context removed meanwhile, say): a tab already on it, else the showing one follows
            var existing = tabs.FindIndex(t => t.Context == currentContext);
            if (existing >= 0)
            {
                index = existing;
            }
            else
            {
                tabs[index] = new ClusterTab(currentContext);
            }
        }

        return new(tabs, index);
    }

    /// <summary>The showing tab moved to another page.</summary>
    public ClusterTabSet WithPath(string path) =>
        Tabs.Count == 0 || Current.Path == path ? this : Replace(Active, Current with { Path = path });

    /// <summary>The app switched cluster (the Clusters page, the palette...): the showing tab is now on it.</summary>
    public ClusterTabSet WithContext(string context) =>
        Tabs.Count == 0 ? new([new ClusterTab(context)], 0)
        : Current.Context == context ? this
        : Replace(Active, new ClusterTab(context, Current.Path));

    /// <summary>A new tab on <paramref name="context"/>, after the showing one, and showing.</summary>
    public ClusterTabSet Open(string context, string? path = null)
    {
        var tabs = Tabs.ToList();
        var at = Tabs.Count == 0 ? 0 : Active + 1;
        tabs.Insert(at, new ClusterTab(context, path));
        return new(tabs, at);
    }

    public ClusterTabSet Select(int index) => index >= 0 && index < Tabs.Count ? this with { Active = index } : this;

    /// <summary>Closes a tab; the last one can't be. Closing the showing tab shows the one after it (else before).</summary>
    public ClusterTabSet Close(int index)
    {
        if (Tabs.Count <= 1 || index < 0 || index >= Tabs.Count)
        {
            return this;
        }

        var tabs = Tabs.ToList();
        tabs.RemoveAt(index);
        var active = index < Active ? Active - 1 : index == Active ? Math.Min(index, tabs.Count - 1) : Active;
        return new(tabs, active);
    }

    private ClusterTabSet Replace(int index, ClusterTab tab)
    {
        var tabs = Tabs.ToList();
        tabs[index] = tab;
        return this with { Tabs = tabs };
    }

    // records compare lists by reference; these compare what's in them
    public bool Equals(ClusterTabSet? other) => other is not null && Active == other.Active && Tabs.SequenceEqual(other.Tabs);

    public override int GetHashCode() => HashCode.Combine(Active, Tabs.Count);
}
