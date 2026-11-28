using KubePilot.Metrics;

namespace KubePilot.Resources;

public enum PodHealth
{
    Running,

    /// <summary>Running, but not every container is ready.</summary>
    NotReady,
    Pending,
    Succeeded,

    /// <summary>Failed, or a container is crash-looping, can't pull its image, was OOM-killed...</summary>
    Failing,
    Terminating,
    Unknown
}

/// <summary>A pod worth looking at, with kubectl's status for it and why it's listed.</summary>
public sealed record ProblemPod(KubeObject Pod, PodHealth Health, string Status, long Restarts, string Why);

/// <summary>A workload with fewer ready replicas than it wants.</summary>
public sealed record ProblemWorkload(KubeObject Item, int Desired, int Ready);

public sealed record NodeSummary(int Total, int Ready, int NotReady, int Cordoned, IReadOnlyList<KubeObject> Problems);

public sealed record PodSummary(IReadOnlyDictionary<PodHealth, int> Counts, int Total, IReadOnlyList<ProblemPod> Problems)
{
    public int Count(PodHealth health) => Counts.TryGetValue(health, out var n) ? n : 0;
}

/// <param name="Allocatable">What the nodes offer pods.</param>
/// <param name="Requests">What scheduled, unfinished pods reserve (sum of container requests).</param>
/// <param name="Used">Actual usage, when metrics-server reports node metrics.</param>
public sealed record CapacitySummary(Usage Allocatable, Usage Requests, Usage Limits, Usage? Used);

/// <summary>
/// The "is anything wrong?" summary for a cluster's overview page, from objects the app already watches.
/// </summary>
public static class ClusterOverview
{
    /// <summary>A pod pending longer than this is a problem (scheduling or image pull trouble), not just starting.</summary>
    public static readonly TimeSpan PendingTooLong = TimeSpan.FromMinutes(5);

    /// <summary>Restarts at or above this make a running pod worth a look, if the last was recent (<see cref="RecentRestart"/>).</summary>
    public const int ManyRestarts = 5;

    /// <summary>
    /// A restart counts as "recent" within this. Lifetime counts alone mislead: a node or Docker Desktop restart bumps
    /// every pod's count, so a long-lived healthy pod can show hundreds.
    /// </summary>
    public static readonly TimeSpan RecentRestart = TimeSpan.FromHours(1);

    /// <summary>When a container in the pod last terminated (so was restarted), if it ever has.</summary>
    public static DateTimeOffset? LastRestart(KubeObject pod) =>
        pod.GetArray("status", "containerStatuses")
            .Select(s => s.TryGetProperty("lastState", out var last) && last.TryGetProperty("terminated", out var t) &&
                         t.TryGetProperty("finishedAt", out var at) && DateTimeOffset.TryParse(at.GetString(), out var time)
                ? time
                : (DateTimeOffset?)null)
            .Max();

    /// <summary>Many restarts, the latest within <see cref="RecentRestart"/>: crash-looping or flapping, not old history.</summary>
    public static bool IsRestartingRecently(KubeObject pod, DateTimeOffset now) =>
        ResourceColumns.PodRestartCount(pod) >= ManyRestarts && LastRestart(pod) is { } last && now - last <= RecentRestart;

    private static readonly HashSet<string> FailingReasons = new(StringComparer.Ordinal)
    {
        "CrashLoopBackOff", "ImagePullBackOff", "ErrImagePull", "InvalidImageName", "Error", "OOMKilled",
        "CreateContainerConfigError", "CreateContainerError", "RunContainerError", "ContainerStatusUnknown",
        "Evicted", "Failed", "DeadlineExceeded", "StartError"
    };

    /// <summary>Classifies a pod from kubectl's status for it (<see cref="ResourceColumns.PodStatus"/>).</summary>
    public static PodHealth Classify(KubeObject pod, out string status)
    {
        status = ResourceColumns.PodStatus(pod);
        var reason = status.StartsWith("Init:", StringComparison.Ordinal) ? status[5..] : status;

        if (status == "Terminating")
        {
            return PodHealth.Terminating;
        }

        if (FailingReasons.Contains(reason) || pod.GetString("status", "phase") == "Failed")
        {
            return PodHealth.Failing;
        }

        return pod.GetString("status", "phase") switch
        {
            "Succeeded" => PodHealth.Succeeded,
            "Pending" => PodHealth.Pending,
            "Running" => AllContainersReady(pod) ? PodHealth.Running : PodHealth.NotReady,
            _ => PodHealth.Unknown
        };
    }

    public static PodSummary Pods(IEnumerable<KubeObject> pods, DateTimeOffset now)
    {
        var counts = new Dictionary<PodHealth, int>();
        var problems = new List<ProblemPod>();
        var total = 0;

        foreach (var pod in pods)
        {
            total++;
            var health = Classify(pod, out var status);
            counts[health] = counts.GetValueOrDefault(health) + 1;

            var restarts = ResourceColumns.PodRestartCount(pod);
            var why = health switch
            {
                PodHealth.Failing => status,
                PodHealth.NotReady => "not ready",
                PodHealth.Pending when now - (pod.CreationTimestamp ?? now) > PendingTooLong => $"pending for {Since(pod, now)}",
                PodHealth.Unknown => "status unknown",
                PodHealth.Running when IsRestartingRecently(pod, now) => $"{restarts} restarts, the last {Ago(LastRestart(pod)!.Value, now)} ago",
                _ => null
            };

            if (why is not null)
            {
                problems.Add(new ProblemPod(pod, health, status, restarts, why));
            }
        }

        // the worst first: failing, then not ready, stuck pending, restarting; most restarts first within each
        var ordered = problems
            .OrderBy(p => p.Health switch { PodHealth.Failing => 0, PodHealth.NotReady => 1, PodHealth.Pending => 2, PodHealth.Unknown => 3, _ => 4 })
            .ThenByDescending(p => p.Restarts)
            .ThenBy(p => p.Pod.Namespace, StringComparer.Ordinal)
            .ThenBy(p => p.Pod.Name, StringComparer.Ordinal)
            .ToList();

        return new PodSummary(counts, total, ordered);
    }

    public static NodeSummary Nodes(IEnumerable<KubeObject> nodes)
    {
        int total = 0, ready = 0, notReady = 0, cordoned = 0;
        var problems = new List<KubeObject>();
        foreach (var node in nodes)
        {
            total++;
            var status = ResourceColumns.NodeStatus(node);
            if (status.Split(',').Contains("Ready"))
            {
                ready++;
            }
            else
            {
                notReady++;
                problems.Add(node);
            }

            if (node.Get("spec", "unschedulable")?.ValueKind == System.Text.Json.JsonValueKind.True)
            {
                cordoned++;
            }
        }

        return new NodeSummary(total, ready, notReady, cordoned, problems.OrderBy(n => n.Name, StringComparer.Ordinal).ToList());
    }

    /// <summary>Deployments, StatefulSets and DaemonSets with fewer ready replicas than desired.</summary>
    public static IReadOnlyList<ProblemWorkload> Workloads(IEnumerable<KubeObject> workloads) =>
        workloads
            .Select(w => w.Kind switch
            {
                "DaemonSet" => new ProblemWorkload(w, Int(w, "status", "desiredNumberScheduled"), Int(w, "status", "numberReady")),
                _ => new ProblemWorkload(w, (int)(w.GetInt64("spec", "replicas") ?? 1), Int(w, "status", "readyReplicas"))
            })
            .Where(p => p.Ready < p.Desired && p.Item.DeletionTimestamp is null)
            .OrderBy(p => p.Item.Namespace, StringComparer.Ordinal)
            .ThenBy(p => p.Item.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Services that select pods but have none ready to serve: traffic to them fails, though the Service itself
    /// looks fine. (Services without a selector, e.g. ExternalName or hand-made Endpoints, are skipped.)
    /// </summary>
    public static IReadOnlyList<(KubeObject Service, string Why)> Services(IEnumerable<KubeObject> services, IReadOnlyList<KubeObject> pods) =>
        services
            .Where(s => s.GetString("spec", "type") != "ExternalName" && LabelSelector.PodSelectorOf(s) is not null)
            .Select(s =>
            {
                var matching = RelatedObjects.Pods(s, pods).Where(p => p.DeletionTimestamp is null).ToList();
                var ready = matching.Count(p => Classify(p, out _) == PodHealth.Running);
                return (Service: s, Why: matching.Count == 0 ? "no pods match its selector" : ready == 0 ? $"none of its {matching.Count} pod{(matching.Count == 1 ? "" : "s")} ready" : null);
            })
            .Where(x => x.Why is not null)
            .Select(x => (x.Service, x.Why!))
            .OrderBy(x => x.Service.Namespace, StringComparer.Ordinal)
            .ThenBy(x => x.Service.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Nodes reporting pressure (memory, disk, PIDs) or an unavailable network: still Ready, perhaps, but in trouble
    /// (pods get evicted, new ones aren't scheduled there).
    /// </summary>
    public static IReadOnlyList<(KubeObject Node, string Condition)> NodePressure(IEnumerable<KubeObject> nodes) =>
        nodes
            .SelectMany(n => n.GetArray("status", "conditions")
                .Where(c => c.TryGetProperty("type", out var t) && t.GetString() is "MemoryPressure" or "DiskPressure" or "PIDPressure" or "NetworkUnavailable" &&
                            c.TryGetProperty("status", out var s) && s.GetString() == "True")
                .Select(c => (Node: n, Condition: c.GetProperty("type").GetString()!)))
            .OrderBy(x => x.Node.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Requests and limits of pods that hold resources on a node (scheduled, not finished) against the nodes'
    /// allocatable; usage from node metrics when there are any.
    /// </summary>
    public static CapacitySummary Capacity(IEnumerable<KubeObject> nodes, IEnumerable<KubeObject> allPods, IEnumerable<KubeObject>? nodeMetrics)
    {
        var allocatable = nodes.Aggregate(new Usage(), (sum, n) => sum + ResourceMetrics.Allocatable(n));

        var requests = new Usage(0, 0);
        var limits = new Usage(0, 0);
        foreach (var pod in allPods)
        {
            if (pod.GetString("spec", "nodeName") is null || pod.GetString("status", "phase") is "Succeeded" or "Failed")
            {
                continue;
            }

            // per container, a missing request counts as 0 here (unlike the pod view, which needs every container)
            foreach (var container in ResourceMetrics.Containers(pod, null))
            {
                requests += new Usage(container.Requests.Cpu ?? 0, container.Requests.Memory ?? 0);
                limits += new Usage(container.Limits.Cpu ?? 0, container.Limits.Memory ?? 0);
            }
        }

        var metrics = nodeMetrics?.ToList();
        Usage? used = metrics is { Count: > 0 } ? metrics.Aggregate(new Usage(), (sum, m) => sum + ResourceMetrics.UsageOf(m)) : null;
        return new CapacitySummary(allocatable, requests, limits, used);
    }

    private static bool AllContainersReady(KubeObject pod)
    {
        var statuses = pod.GetArray("status", "containerStatuses").ToList();
        return statuses.Count > 0 && statuses.All(s => s.TryGetProperty("ready", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.True);
    }

    private static int Int(KubeObject item, params string[] path) => (int)(item.GetInt64(path) ?? 0);

    private static string Since(KubeObject pod, DateTimeOffset now) => Ago(pod.CreationTimestamp ?? now, now);

    private static string Ago(DateTimeOffset time, DateTimeOffset now)
    {
        var age = now - time;
        return age.TotalHours >= 1 ? $"{(int)age.TotalHours}h{age.Minutes}m" : $"{(int)age.TotalMinutes}m";
    }
}
