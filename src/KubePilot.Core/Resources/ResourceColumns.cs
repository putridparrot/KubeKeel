using System.Text.Json;

namespace KubePilot.Resources;

/// <summary>
/// A column in a resource list. <see cref="SortKey"/> lets e.g. Age sort by timestamp rather than by text.
/// </summary>
public sealed record ResourceColumn(string Title, Func<KubeObject, string?> Value, Func<KubeObject, IComparable?>? SortKey = null)
{
    public IComparable? SortValue(KubeObject item) => SortKey is null ? Value(item) : SortKey(item);
}

/// <summary>
/// Column definitions per resource type. Known kinds get kubectl-like columns; anything else
/// (including CRDs) gets Namespace/Name/Age.
/// </summary>
public static class ResourceColumns
{
    public static readonly ResourceColumn Namespace = new("Namespace", o => o.Namespace);
    public static readonly ResourceColumn Name = new("Name", o => o.Name);

    // sort by creation time, not text ("9d" > "10d" as strings); ascending age = youngest first
    public static readonly ResourceColumn Age = new("Age", o => o.Age, o => o.CreationTimestamp is { } t ? -t.ToUnixTimeSeconds() : null);

    public static IReadOnlyList<ResourceColumn> For(ResourceType type)
    {
        var specific = (type.Group, type.Kind) switch
        {
            ("", "Pod") => PodColumns,
            ("apps", "Deployment") => DeploymentColumns,
            ("", "Node") => NodeColumns,
            _ => null
        };

        if (specific is not null)
        {
            return type.Namespaced ? [Namespace, .. specific] : specific;
        }

        return type.Namespaced ? [Namespace, Name, Age] : [Name, Age];
    }

    private static readonly ResourceColumn[] PodColumns =
    [
        Name,
        new("Ready", PodReady),
        new("Status", PodStatus),
        new("Restarts", PodRestarts, o => PodRestartCount(o)),
        new("Node", o => o.GetString("spec", "nodeName")),
        new("IP", o => o.GetString("status", "podIP")),
        Age
    ];

    private static readonly ResourceColumn[] DeploymentColumns =
    [
        Name,
        new("Ready", o => $"{o.GetInt64("status", "readyReplicas") ?? 0}/{o.GetInt64("spec", "replicas") ?? 1}"),
        new("Up-to-date", o => (o.GetInt64("status", "updatedReplicas") ?? 0).ToString(), o => o.GetInt64("status", "updatedReplicas") ?? 0),
        new("Available", o => (o.GetInt64("status", "availableReplicas") ?? 0).ToString(), o => o.GetInt64("status", "availableReplicas") ?? 0),
        Age
    ];

    private static readonly ResourceColumn[] NodeColumns =
    [
        Name,
        new("Status", NodeStatus),
        new("Roles", NodeRoles),
        new("Version", o => o.GetString("status", "nodeInfo", "kubeletVersion")),
        new("Internal IP", o => o.GetArray("status", "addresses")
            .Where(a => a.TryGetProperty("type", out var t) && t.GetString() == "InternalIP")
            .Select(a => a.GetProperty("address").GetString())
            .FirstOrDefault()),
        Age
    ];

    /// <summary>"ready/total" containers, like kubectl's READY column.</summary>
    public static string PodReady(KubeObject pod)
    {
        var statuses = pod.GetArray("status", "containerStatuses").ToList();
        var total = Math.Max(statuses.Count, pod.GetArray("spec", "containers").Count());
        var ready = statuses.Count(s => s.TryGetProperty("ready", out var r) && r.ValueKind == JsonValueKind.True);
        return $"{ready}/{total}";
    }

    /// <summary>
    /// A kubectl-like STATUS: Terminating, an init-container state ("Init:CrashLoopBackOff"), a container's
    /// waiting/terminated reason (CrashLoopBackOff, ImagePullBackOff, OOMKilled...), or else the phase.
    /// </summary>
    public static string PodStatus(KubeObject pod)
    {
        if (pod.DeletionTimestamp is not null)
        {
            return "Terminating";
        }

        var reason = pod.GetString("status", "reason") ?? pod.GetString("status", "phase") ?? "Unknown";

        foreach (var init in pod.GetArray("status", "initContainerStatuses"))
        {
            if (StateReason(init, includeCompleted: false) is { } initReason)
            {
                return $"Init:{initReason}";
            }
        }

        foreach (var container in pod.GetArray("status", "containerStatuses"))
        {
            if (StateReason(container, includeCompleted: true) is { } containerReason)
            {
                reason = containerReason;
                break;
            }
        }

        return reason;
    }

    private static string? StateReason(JsonElement status, bool includeCompleted)
    {
        if (!status.TryGetProperty("state", out var state))
        {
            return null;
        }

        if (state.TryGetProperty("waiting", out var waiting))
        {
            return waiting.TryGetProperty("reason", out var r) ? r.GetString() : "Waiting";
        }

        if (state.TryGetProperty("terminated", out var terminated))
        {
            var exitCode = terminated.TryGetProperty("exitCode", out var e) && e.TryGetInt32(out var code) ? code : 0;
            if (!includeCompleted && exitCode == 0)
            {
                return null; // an init container that finished successfully
            }

            if (terminated.TryGetProperty("reason", out var r) && r.GetString() is { Length: > 0 } text)
            {
                return text;
            }

            return terminated.TryGetProperty("signal", out var s) && s.TryGetInt32(out var signal) && signal != 0
                ? $"Signal:{signal}"
                : $"ExitCode:{exitCode}";
        }

        return null;
    }

    public static long PodRestartCount(KubeObject pod) =>
        pod.GetArray("status", "containerStatuses")
            .Sum(s => s.TryGetProperty("restartCount", out var r) && r.TryGetInt64(out var n) ? n : 0);

    /// <summary>The restart count, with how long ago the last restart was, e.g. "3 (5m ago)".</summary>
    public static string PodRestarts(KubeObject pod)
    {
        var count = PodRestartCount(pod);
        var lastFinished = pod.GetArray("status", "containerStatuses")
            .Select(s => s.TryGetProperty("lastState", out var last) && last.TryGetProperty("terminated", out var t) &&
                         t.TryGetProperty("finishedAt", out var f) && DateTimeOffset.TryParse(f.GetString(), out var time)
                ? time
                : (DateTimeOffset?)null)
            .Max();

        return count > 0 && lastFinished is { } finished
            ? $"{count} ({((DateTime?)finished.UtcDateTime).ToAgeText()} ago)"
            : count.ToString();
    }

    /// <summary>Ready/NotReady/Unknown from the Ready condition, plus SchedulingDisabled when cordoned.</summary>
    public static string NodeStatus(KubeObject node)
    {
        var ready = node.GetArray("status", "conditions")
            .FirstOrDefault(c => c.TryGetProperty("type", out var t) && t.GetString() == "Ready");
        var status = ready.ValueKind == JsonValueKind.Object && ready.TryGetProperty("status", out var s)
            ? s.GetString() switch { "True" => "Ready", "False" => "NotReady", _ => "Unknown" }
            : "Unknown";

        return node.Get("spec", "unschedulable") is { ValueKind: JsonValueKind.True } ? $"{status},SchedulingDisabled" : status;
    }

    /// <summary>Roles from node-role.kubernetes.io/&lt;role&gt; labels (and the legacy kubernetes.io/role label).</summary>
    public static string NodeRoles(KubeObject node)
    {
        const string prefix = "node-role.kubernetes.io/";
        var roles = node.Labels
            .Where(l => l.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(l => l.Key[prefix.Length..])
            .Where(r => r.Length > 0)
            .ToList();

        if (node.Labels.TryGetValue("kubernetes.io/role", out var legacy) && legacy.Length > 0 && !roles.Contains(legacy))
        {
            roles.Add(legacy);
        }

        return roles.Count == 0 ? "<none>" : string.Join(",", roles.Order(StringComparer.Ordinal));
    }

    private static string ToAgeText(this DateTime? time) => KubePilot.Extensions.DateTimeExtensions.ToAge(time);
}
