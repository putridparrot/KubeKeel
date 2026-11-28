namespace KubePilot.Resources;

public enum HealthLevel
{
    Ok,

    /// <summary>Worth a look: not fully ready, pending a while, restarting a lot, cordoned...</summary>
    Warning,

    /// <summary>Broken: failing, crash-looping, not ready node, lost volume...</summary>
    Problem
}

/// <param name="Reason">Why, in a few words (shown with the icon, so state is never colour alone).</param>
public sealed record Health(HealthLevel Level, string? Reason = null)
{
    public static readonly Health Ok = new(HealthLevel.Ok);
}

/// <summary>
/// Whether an object looks healthy, for kinds where that has a clear meaning (pods, workloads, nodes, jobs,
/// claims, events). Lists use it to make problems stand out and to filter to them.
/// </summary>
public static class ResourceHealth
{
    /// <summary>True for kinds <see cref="Of"/> can judge; lists of other kinds show no health column.</summary>
    public static bool Supports(ResourceType type) =>
        (type.Group, type.Kind) is ("", "Pod") or ("", "Node") or ("", "PersistentVolumeClaim") or ("", "Event")
            or ("apps", "Deployment") or ("apps", "StatefulSet") or ("apps", "DaemonSet") or ("apps", "ReplicaSet")
            or ("batch", "Job");

    public static Health Of(KubeObject item, DateTimeOffset now)
    {
        switch (item.Kind)
        {
            case "Pod":
                var health = ClusterOverview.Classify(item, out var status);
                var restarts = ResourceColumns.PodRestartCount(item);
                return health switch
                {
                    PodHealth.Failing => new Health(HealthLevel.Problem, status),
                    PodHealth.NotReady => new Health(HealthLevel.Warning, "running, not ready"),
                    PodHealth.Unknown => new Health(HealthLevel.Warning, "status unknown"),
                    PodHealth.Pending when now - (item.CreationTimestamp ?? now) > ClusterOverview.PendingTooLong =>
                        new Health(HealthLevel.Warning, $"pending: {status}"),
                    PodHealth.Running when ClusterOverview.IsRestartingRecently(item, now) => new Health(HealthLevel.Warning, $"{restarts} restarts, the last within the hour"),
                    _ => Health.Ok
                };

            case "Deployment" or "StatefulSet" or "ReplicaSet" or "DaemonSet":
                return ClusterOverview.Workloads([item]) is [var w]
                    ? new Health(HealthLevel.Warning, $"{w.Ready}/{w.Desired} ready")
                    : Health.Ok;

            case "Node":
                var nodeStatus = ResourceColumns.NodeStatus(item);
                if (!nodeStatus.Split(',').Contains("Ready"))
                {
                    return new Health(HealthLevel.Problem, nodeStatus);
                }

                return nodeStatus.Contains("SchedulingDisabled", StringComparison.Ordinal)
                    ? new Health(HealthLevel.Warning, "cordoned")
                    : Health.Ok;

            case "Job":
                var failed = item.GetInt64("status", "failed") ?? 0;
                var jobFailed = item.GetArray("status", "conditions")
                    .Any(c => c.TryGetProperty("type", out var t) && t.GetString() == "Failed" &&
                              c.TryGetProperty("status", out var s) && s.GetString() == "True");
                return jobFailed ? new Health(HealthLevel.Problem, "failed")
                    : failed > 0 ? new Health(HealthLevel.Warning, $"{failed} failed attempt{(failed == 1 ? "" : "s")}")
                    : Health.Ok;

            case "PersistentVolumeClaim":
                return item.GetString("status", "phase") switch
                {
                    "Lost" => new Health(HealthLevel.Problem, "lost its volume"),
                    "Pending" when now - (item.CreationTimestamp ?? now) > ClusterOverview.PendingTooLong => new Health(HealthLevel.Warning, "pending"),
                    _ => Health.Ok
                };

            case "Event":
                return item.GetString("type") == "Warning" ? new Health(HealthLevel.Warning, item.GetString("reason")) : Health.Ok;

            default:
                return Health.Ok;
        }
    }
}
