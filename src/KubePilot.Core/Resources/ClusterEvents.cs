namespace KubePilot.Resources;

/// <summary>A core/v1 Event, read into the fields the events page shows.</summary>
public sealed record ClusterEvent(
    string Key,
    string? Type,
    string? Reason,
    string? Message,
    long Count,
    DateTimeOffset? LastSeen,
    string? ObjectApiVersion,
    string? ObjectKind,
    string? ObjectName,
    string? ObjectNamespace,
    string? Source)
{
    public bool IsWarning => Type == "Warning";

    /// <summary>
    /// A warning that means something failed (shown red, not orange): a failed pull/mount/schedule, a crash loop, a
    /// failing probe, an OOM kill, an eviction. Other warnings (e.g. a transient DNS or scaling note) stay amber.
    /// </summary>
    public bool IsFailure => IsWarning && Reason is { } r &&
        (r.StartsWith("Failed", StringComparison.Ordinal) || r.StartsWith("Err", StringComparison.Ordinal) ||
         r is "BackOff" or "CrashLoopBackOff" or "Unhealthy" or "Evicted" or "OOMKilling" or "Killing" or "NodeNotReady" or "FreeDiskSpaceFailed");

    /// <summary>"kind/name" as kubectl get events prints the object.</summary>
    public string ObjectLabel => ObjectKind is null ? ObjectName ?? "" : $"{ObjectKind.ToLowerInvariant()}/{ObjectName}";
}

/// <summary>Reading and filtering events for the cluster-wide events page.</summary>
public static class ClusterEvents
{
    public static ClusterEvent Read(KubeObject e) => new(
        e.Key,
        e.GetString("type"),
        e.GetString("reason"),
        e.GetString("message"),
        e.GetInt64("count") ?? e.GetInt64("series", "count") ?? 1,
        ResourceColumns.EventTime(e),
        e.GetString("involvedObject", "apiVersion"),
        e.GetString("involvedObject", "kind"),
        e.GetString("involvedObject", "name"),
        e.GetString("involvedObject", "namespace"),
        e.GetString("source", "component") ?? e.GetString("reportingComponent"));

    /// <summary>
    /// Newest first. <paramref name="text"/> matches (case-insensitively) the reason, message or object, so
    /// e.g. "BackOff", "OOM" or "pod/web" all work.
    /// </summary>
    public static IReadOnlyList<ClusterEvent> Filter(IEnumerable<ClusterEvent> events, bool warningsOnly, string? text) =>
        events
            .Where(e => !warningsOnly || e.IsWarning)
            .Where(e => string.IsNullOrWhiteSpace(text) || Contains(e.Reason, text) || Contains(e.Message, text) || Contains(e.ObjectLabel, text))
            .OrderByDescending(e => e.LastSeen ?? DateTimeOffset.MinValue)
            .ToList();

    /// <summary>The route that lists the event's object with it selected, or null when the type isn't served.</summary>
    public static string? ObjectLink(DiscoveryResult discovery, ClusterEvent e)
    {
        if (e.ObjectName is null || discovery.FindKind(e.ObjectApiVersion, e.ObjectKind) is not { CanList: true } type)
        {
            return null;
        }

        var key = KubeObject.KeyFor(type.Namespaced ? e.ObjectNamespace : null, e.ObjectName);
        return $"{type.RoutePath}?select={Uri.EscapeDataString(key)}";
    }

    private static bool Contains(string? value, string text) => value?.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase) == true;
}
