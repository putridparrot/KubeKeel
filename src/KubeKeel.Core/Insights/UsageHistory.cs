using KubeKeel.Api;
using KubeKeel.Metrics;

namespace KubeKeel.Insights;

/// <summary>What one container (of one pod) used over the window, from Prometheus: CPU in cores, memory in bytes.</summary>
/// <param name="Since">The first sample in the window: how much of it there's data for.</param>
/// <param name="Periods">CFS periods over the throttling window (only a container with a CPU limit has them).</param>
/// <param name="ThrottledPeriods">Of those, the ones it was throttled in (wanted more CPU than its limit allowed).</param>
public sealed record ContainerUsage(string Namespace, string Pod, string Container)
{
    public double? CpuP95 { get; init; }
    public double? CpuPeak { get; init; }
    public double? MemoryP95 { get; init; }
    public double? MemoryPeak { get; init; }
    public DateTimeOffset? Since { get; init; }
    public double? Periods { get; init; }
    public double? ThrottledPeriods { get; init; }

    /// <summary>The whole pod's use (<see cref="Container"/> is empty): the runtime doesn't report its containers separately.</summary>
    public bool WholePod => Container.Length == 0;
}

/// <summary>
/// Every container's CPU and memory use over the last <see cref="Window"/> (and throttling over the last
/// <see cref="ThrottleWindow"/>), per pod, past pods included: a workload is judged on all the pods it ran, so a
/// rollout doesn't wipe its history. For the rules that compare what's asked for with what's used.
/// </summary>
/// <param name="Source">The Prometheus it came from, as shown.</param>
public sealed record UsageHistory(IReadOnlyList<ContainerUsage> Containers, TimeSpan Window, TimeSpan ThrottleWindow, string Source)
{
    private ILookup<string, ContainerUsage>? _byNamespace;

    public IEnumerable<ContainerUsage> InNamespace(string? ns) => (_byNamespace ??= Containers.ToLookup(c => c.Namespace))[ns ?? ""];
}

/// <summary>Reads <see cref="UsageHistory"/> with a handful of queries over the whole cluster (or namespace), not one per pod.</summary>
public static class UsageHistoryReader
{
    /// <summary>
    /// The queries, by what they fill in: use over the thresholds' history, throttling over their (shorter, recent)
    /// throttle window; <paramref name="ns"/> limits them to a namespace.
    /// </summary>
    public static IReadOnlyList<(string What, string Query)> Queries(string? ns, EfficiencyThresholds efficiency)
    {
        var inNamespace = ns is null ? "" : $",namespace=\"{PrometheusMetrics.Escape(ns)}\"";
        var labels = "container!=\"\",container!=\"POD\"" + inNamespace;
        var podLabels = PrometheusMetrics.PodCgroup + inNamespace;
        var days = $"{efficiency.HistoryDays}d";
        var throttle = $"{efficiency.ThrottleWindowHours}h";

        // per container; where the runtime reports only each pod's cgroup (Docker Desktop's cri-dockerd), the whole
        // pod instead (no container label: ContainerUsage.WholePod), for pods with nothing per container
        string Either(string aggregate, string inner) =>
            $"({aggregate} by (namespace,pod,container) ({string.Format(inner, labels)})) or on(namespace,pod) ({aggregate} by (namespace,pod) ({string.Format(inner, podLabels)}))";

        // cores, averaged over 5 minutes, sampled every 5 minutes; working set (what the OOM killer counts), the
        // same; max by: some installs scrape a container twice (cAdvisor's and the kubelet's)
        var cpu = Either("sum", "rate(container_cpu_usage_seconds_total{{{0}}}[5m])");
        var memory = Either("max", "container_memory_working_set_bytes{{{0}}}");
        return
        [
            ("cpu-p95", $"quantile_over_time(0.95, ({cpu})[{days}:5m])"),
            ("cpu-peak", $"max_over_time(({cpu})[{days}:5m])"),
            ("memory-p95", $"quantile_over_time(0.95, ({memory})[{days}:5m])"),
            ("memory-peak", $"max_over_time(({memory})[{days}:5m])"),
            ("since", $"min_over_time(timestamp({memory})[{days}:1h])"),
            ("periods", Either("sum", $"increase(container_cpu_cfs_periods_total{{{{{{0}}}}}}[{throttle}])")),
            ("throttled", Either("sum", $"increase(container_cpu_cfs_throttled_periods_total{{{{{{0}}}}}}[{throttle}])")),
        ];
    }

    /// <summary>Reads it; a failure to ask Prometheus is a problem (shown with the scan), not an exception.</summary>
    public static async Task<(UsageHistory? History, string? Problem)> ReadAsync(IKubeApi api, PrometheusEndpoint endpoint, string? ns, DateTimeOffset now,
        EfficiencyThresholds? efficiency = null, CancellationToken cancellationToken = default)
    {
        efficiency = (efficiency ?? new EfficiencyThresholds()).Normalized();
        var queries = Queries(ns, efficiency);
        IReadOnlyList<(IReadOnlyDictionary<string, string> Labels, double Value)>[] answers;
        try
        {
            answers = await Task.WhenAll(queries.Select(q => PrometheusMetrics.VectorAsync(api, endpoint, q.Query, now, cancellationToken)));
        }
        catch (KubeApiException e) when ((int)e.StatusCode == 403)
        {
            return (null, $"({endpoint}) can't be queried through the API server: that needs permission to proxy to its Service (services/proxy)");
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, $"({endpoint}) didn't answer: {e.Message}");
        }

        var containers = new Dictionary<(string, string, string), ContainerUsage>();
        for (var i = 0; i < queries.Count; i++)
        {
            foreach (var (labels, value) in answers[i])
            {
                if (!labels.TryGetValue("namespace", out var n) || !labels.TryGetValue("pod", out var pod))
                {
                    continue;
                }

                var container = labels.GetValueOrDefault("container") ?? ""; // none: the whole pod's
                var key = (n, pod, container);
                var usage = containers.GetValueOrDefault(key) ?? new ContainerUsage(n, pod, container);
                containers[key] = queries[i].What switch
                {
                    "cpu-p95" => usage with { CpuP95 = value },
                    "cpu-peak" => usage with { CpuPeak = value },
                    "memory-p95" => usage with { MemoryP95 = value },
                    "memory-peak" => usage with { MemoryPeak = value },
                    "since" => usage with { Since = DateTimeOffset.FromUnixTimeSeconds((long)value) },
                    "periods" => usage with { Periods = value },
                    _ => usage with { ThrottledPeriods = value }
                };
            }
        }

        return (new UsageHistory(containers.Values.ToList(), efficiency.History, efficiency.ThrottleWindow, endpoint.ToString()), null);
    }
}
