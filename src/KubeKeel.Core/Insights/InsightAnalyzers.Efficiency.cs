using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using KubeKeel.Metrics;
using KubeKeel.Resources;

namespace KubeKeel.Insights;

/// <summary>
/// Efficiency: what's asked for against what's used (from Prometheus, over days), and what's kept but unused.
/// </summary>
public static partial class InsightAnalyzers
{
    // a property, not a field: All (in the other half of this class) may be initialised first
    private static IReadOnlyList<string> RightSizingKinds => ["Pod", "Deployment", "StatefulSet", "DaemonSet", "HorizontalPodAutoscaler"];

    // the thresholds (how much history, headroom, saving, throttling) are the user's: InsightInput.Efficiency

    // 100 seconds of running at the usual 100ms period: less, and a share means little
    private const double MinimumPeriods = 1000;

    private const decimal Mi = 1024 * 1024;

    /// <summary>A container of a workload, with the use of every pod the workload ran in the window.</summary>
    private sealed record Sized(KubeObject Workload, JsonElement Spec, JsonElement Container, string Name, long Replicas, IReadOnlyList<ContainerUsage> Usage, TimeSpan Window)
    {
        public DateTimeOffset? Since => Usage.Min(u => u.Since);
    }

    // Deployments, StatefulSets and DaemonSets (what can be patched); their pods by name, as Kubernetes names them
    private static IEnumerable<Sized> SizedContainers(InsightInput input)
    {
        if (input.Usage is not { } usage)
        {
            yield break;
        }

        foreach (var workload in input.OfKind("Deployment").Concat(input.OfKind("StatefulSet")).Concat(input.OfKind("DaemonSet")))
        {
            if (InsightEngine.ControllerOf(workload) is not null)
            {
                continue; // run by an operator, which would put its requests back
            }

            var replicas = workload.Kind == "DaemonSet" ? workload.GetInt64("status", "desiredNumberScheduled") ?? 1 : workload.GetInt64("spec", "replicas") ?? 1;
            if (replicas == 0 || PrometheusMetrics.PodNamePattern(workload.Kind!, workload.Name) is not { } pattern || InsightEngine.PodSpecOf(workload) is not { } spec
                || !spec.TryGetProperty("containers", out var containers) || containers.ValueKind != JsonValueKind.Array)
            {
                continue; // scaled to zero, it holds nothing back
            }

            var pods = new Regex($"^(?:{pattern})$", RegexOptions.CultureInvariant);
            var used = usage.InNamespace(workload.Namespace).Where(u => pods.IsMatch(u.Pod)).ToList();
            var only = containers.GetArrayLength() == 1;
            foreach (var container in containers.EnumerateArray())
            {
                if (Str(container, "name") is not { } name)
                {
                    continue;
                }

                // its own use; else, as the pod's only container, the pod's (a runtime that reports pods only). A pod
                // of several can't be split between them, so those aren't judged
                var mine = used.Where(u => u.Container == name).ToList();
                if (mine.Count == 0 && only)
                {
                    mine = used.Where(u => u.WholePod).ToList();
                }

                if (mine.Count > 0)
                {
                    yield return new Sized(workload, spec, container, name, replicas, mine, usage.Window);
                }
            }
        }
    }

    private static decimal? Quantity(JsonElement container, string which, string resource) =>
        container.TryGetProperty("resources", out var r) && r.ValueKind == JsonValueKind.Object && r.TryGetProperty(which, out var w) && w.ValueKind == JsonValueKind.Object
        && w.TryGetProperty(resource, out var q)
            ? ResourceMetrics.Parse(q.ValueKind == JsonValueKind.String ? q.GetString() : q.GetRawText())
            : null;

    // judged only on enough history
    private static bool LongEnough(Sized s, InsightInput input) => s.Since is { } since && input.Now - since >= input.Efficiency.Normalized().MinimumHistory;

    private static string Span(TimeSpan span) =>
        span.TotalDays >= 1 ? $"{span.TotalDays.ToString("0.#", CultureInfo.InvariantCulture)} days" : $"{span.TotalHours:0} hours";

    private static string Pods(int count) => count == 1 ? "1 pod" : $"{count} pods";

    // the history, and (where it's the pod's) why it's not the container's own
    private static string History(Sized s, InsightInput input) =>
        $"{Span(input.Now - s.Since!.Value)} of the last {Span(s.Window)}, {Pods(s.Usage.Count)}" +
        (s.Usage.Any(u => u.WholePod) ? " (measured for the whole pod: this cluster's runtime doesn't report containers separately)" : "");

    // ---------- asks for far more CPU than it uses ----------

    private static IEnumerable<InsightFinding> OverRequestedCpu(InsightRule rule, InsightInput input)
    {
        var t = input.Efficiency.Normalized();
        foreach (var s in SizedContainers(input))
        {
            if (Quantity(s.Container, "requests", "cpu") is not { } request || s.Usage.Max(u => u.CpuP95) is not { } p95 || !LongEnough(s, input))
            {
                continue;
            }

            var used = (decimal)p95;
            var suggested = Math.Max(Math.Ceiling(used * t.CpuHeadroom * 100) / 100, 0.01m); // up to 10m
            if (request - suggested < t.MinimumCpuSaving || suggested > request * t.MostOfRequest)
            {
                continue;
            }

            var evidence = new List<InsightEvidence>
            {
                new("CPU request", ResourceMetrics.FormatCpu(request)),
                new("used (95% of the time under)", ResourceMetrics.FormatCpu(used)),
                new("used at its busiest (5 minutes)", s.Usage.Max(u => u.CpuPeak) is { } peak ? ResourceMetrics.FormatCpu((decimal)peak) : "?"),
                new("history", History(s, input)),
                new("held back in all", $"{ResourceMetrics.FormatCpu((request - used) * s.Replicas)} ({s.Replicas} × {ResourceMetrics.FormatCpu(request - used)})"),
            };
            AddAutoscaler(evidence, input, s.Workload, "cpu");

            yield return new InsightFinding(rule, s.Workload, s.Name,
                $"{s.Name} asks for {ResourceMetrics.FormatCpu(request)} CPU but uses {ResourceMetrics.FormatCpu(used)} or less 95% of the time",
                evidence)
            {
                Target = s.Spec,
                Item = s.Container,
                Suggestions = new Dictionary<string, string> { ["cpu"] = ResourceMetrics.FormatCpu(suggested) }
            };
        }
    }

    // ---------- asks for far more memory than it ever uses ----------

    private static IEnumerable<InsightFinding> OverRequestedMemory(InsightRule rule, InsightInput input)
    {
        var t = input.Efficiency.Normalized();
        foreach (var s in SizedContainers(input))
        {
            if (Quantity(s.Container, "requests", "memory") is not { } request || s.Usage.Max(u => u.MemoryPeak) is not { } peak || !LongEnough(s, input))
            {
                continue;
            }

            var most = (decimal)peak;
            var suggested = Math.Max(Math.Ceiling(most * t.MemoryHeadroom / Mi / 16) * 16, 32) * Mi; // up to 16Mi
            if (request - suggested < t.MinimumMemorySaving || suggested > request * t.MostOfRequest)
            {
                continue;
            }

            var evidence = new List<InsightEvidence>
            {
                new("memory request", ResourceMetrics.FormatMemory(request)),
                new("used at most", ResourceMetrics.FormatMemory(most)),
                new("used (95% of the time under)", s.Usage.Max(u => u.MemoryP95) is { } p95 ? ResourceMetrics.FormatMemory((decimal)p95) : "?"),
                new("memory limit", Quantity(s.Container, "limits", "memory") is { } limit ? ResourceMetrics.FormatMemory(limit) : "(not set)"),
                new("history", History(s, input)),
                new("held back in all", $"{ResourceMetrics.FormatMemory((request - most) * s.Replicas)} ({s.Replicas} × {ResourceMetrics.FormatMemory(request - most)})"),
            };
            AddAutoscaler(evidence, input, s.Workload, "memory");

            yield return new InsightFinding(rule, s.Workload, s.Name,
                $"{s.Name} asks for {ResourceMetrics.FormatMemory(request)} memory but has used at most {ResourceMetrics.FormatMemory(most)}",
                evidence)
            {
                Target = s.Spec,
                Item = s.Container,
                Suggestions = new Dictionary<string, string> { ["memory"] = $"{suggested / Mi:0}Mi" }
            };
        }
    }

    // a lower request means more replicas, where an autoscaler measures use against it
    private static void AddAutoscaler(List<InsightEvidence> evidence, InsightInput input, KubeObject workload, string resource)
    {
        if (AutoscalerOf(input, workload) is { } hpa && UtilizationTargets(hpa).Any(t => t.Resource == resource))
        {
            evidence.Add(new("autoscaler", $"{hpa.Name} scales it on {resource} use against the request: a lower request means more replicas for the same load"));
        }
    }

    private static KubeObject? AutoscalerOf(InsightInput input, KubeObject workload) =>
        input.OfKind("HorizontalPodAutoscaler").FirstOrDefault(h => h.Namespace == workload.Namespace
                                                                   && h.GetString("spec", "scaleTargetRef", "kind") == workload.Kind
                                                                   && h.GetString("spec", "scaleTargetRef", "name") == workload.Name);

    // ---------- held back by its CPU limit ----------

    private static IEnumerable<InsightFinding> CpuThrottled(InsightRule rule, InsightInput input)
    {
        // the pods running now: a limit raised (a rollout) shows at once, not when the old pods age out of the window
        var running = input.OfKind("Pod").Select(p => (p.Namespace ?? "", p.Name)).ToHashSet();
        var t = input.Efficiency.Normalized();
        foreach (var s in SizedContainers(input))
        {
            if (Quantity(s.Container, "limits", "cpu") is not { } limit)
            {
                continue; // no limit, never throttled
            }

            var now = s.Usage.Where(u => running.Contains((u.Namespace, u.Pod))).ToList();
            var periods = now.Sum(u => u.Periods ?? 0);
            var throttled = now.Sum(u => u.ThrottledPeriods ?? 0);
            if (periods < MinimumPeriods || throttled / periods < t.Throttled)
            {
                continue;
            }

            var peak = s.Usage.Max(u => u.CpuPeak) is { } p ? (decimal)p : 0;
            var suggested = Math.Ceiling(Math.Max(limit * t.ThrottleLimitIncrease, peak * t.CpuHeadroom) * 20) / 20; // up to 50m
            var share = throttled / periods;

            yield return new InsightFinding(rule, s.Workload, s.Name,
                $"{s.Name} is held back by its {ResourceMetrics.FormatCpu(limit)} CPU limit {share * 100:0}% of the time it runs",
                [
                    new("CPU limit", ResourceMetrics.FormatCpu(limit)),
                    new("CPU request", Quantity(s.Container, "requests", "cpu") is { } request ? ResourceMetrics.FormatCpu(request) : "(not set)"),
                    new("throttled", $"{share * 100:0}% of its CPU periods, over the last {Span(input.Usage!.ThrottleWindow)} ({Pods(now.Count)} running now)"),
                    new("used at its busiest (5 minutes)", peak > 0 ? ResourceMetrics.FormatCpu(peak) : "?"),
                ])
            {
                Target = s.Spec,
                Item = s.Container,
                Suggestions = new Dictionary<string, string> { ["cpu"] = ResourceMetrics.FormatCpu(suggested) }
            };
        }
    }

    // ---------- a volume claim nothing mounts ----------

    /// <summary>Younger than this, a claim may be waiting for the pod that's coming to use it.</summary>
    public static readonly TimeSpan UnusedClaimAge = TimeSpan.FromHours(1);

    private static IEnumerable<InsightFinding> UnusedVolumeClaim(InsightRule rule, InsightInput input)
    {
        // named by a pod, or a workload's template (a Deployment scaled to zero, a CronJob between runs, counts)
        var mounted = new HashSet<(string, string)>();
        foreach (var item in InsightRule.PodSpecKinds.SelectMany(input.OfKind))
        {
            if (InsightEngine.PodSpecOf(item) is { } spec && spec.TryGetProperty("volumes", out var volumes) && volumes.ValueKind == JsonValueKind.Array)
            {
                foreach (var volume in volumes.EnumerateArray())
                {
                    if (volume.TryGetProperty("persistentVolumeClaim", out var claim) && Str(claim, "claimName") is { } name)
                    {
                        mounted.Add((item.Namespace ?? "", name));
                    }
                }
            }
        }

        var sets = input.OfKind("StatefulSet").ToLookup(s => s.Namespace ?? "");
        foreach (var pvc in input.OfKind("PersistentVolumeClaim"))
        {
            var ns = pvc.Namespace ?? "";
            if (pvc.GetString("status", "phase") != "Bound" || pvc.GetArray("metadata", "ownerReferences").Any()
                || pvc.CreationTimestamp is not { } created || input.Now - created < UnusedClaimAge || mounted.Contains((ns, pvc.Name)))
            {
                continue; // pending (another rule), owned (a pod's ephemeral volume: goes with it), new, or in use
            }

            // a StatefulSet's: <template>-<set>-<ordinal>, in use while the set runs that ordinal
            string? left = null;
            foreach (var set in sets[ns])
            {
                foreach (var template in set.GetArray("spec", "volumeClaimTemplates"))
                {
                    var prefix = $"{(template.TryGetProperty("metadata", out var m) ? Str(m, "name") : null)}-{set.Name}-";
                    if (pvc.Name.StartsWith(prefix, StringComparison.Ordinal) && long.TryParse(pvc.Name[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal))
                    {
                        var start = set.GetInt64("spec", "ordinals", "start") ?? 0;
                        var replicas = set.GetInt64("spec", "replicas") ?? 1;
                        left = ordinal >= start && ordinal < start + replicas ? "" : $"Kept from StatefulSet {set.Name}'s replica {ordinal}, which it no longer runs ({replicas} now)";
                    }
                }
            }

            if (left == "")
            {
                continue; // the set mounts it (its pod may just be starting)
            }

            var size = pvc.GetString("status", "capacity", "storage") ?? pvc.GetString("spec", "resources", "requests", "storage") ?? "?";
            var storageClass = pvc.GetString("spec", "storageClassName");
            yield return new InsightFinding(rule, pvc, null,
                left ?? $"{size}{(storageClass is null ? "" : $" ({storageClass})")} that no pod or workload mounts",
                [
                    new("capacity", size),
                    new("storage class", storageClass ?? "(default)"),
                    new("volume", pvc.GetString("spec", "volumeName") ?? "?"),
                    new("created", created.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)),
                ]);
        }
    }

    // ---------- an autoscaler that can't measure use ----------

    /// <summary>
    /// What an autoscaler scales on as a share of the request (Utilization): (resource, a container for a
    /// ContainerResource metric, the target as shown). With no metrics, CPU at 80% (its default).
    /// </summary>
    private static IEnumerable<(string Resource, string? Container, string Target)> UtilizationTargets(KubeObject hpa)
    {
        var metrics = hpa.GetArray("spec", "metrics").ToList();
        if (metrics.Count == 0)
        {
            yield return ("cpu", null, hpa.GetInt64("spec", "targetCPUUtilizationPercentage") is { } v1 ? $"{v1}% of the request" : "80% of the request (the default)");
            yield break;
        }

        foreach (var metric in metrics)
        {
            var (key, container) = Str(metric, "type") switch
            {
                "Resource" => ("resource", false),
                "ContainerResource" => ("containerResource", true),
                _ => (null, false)
            };
            if (key is null || !metric.TryGetProperty(key, out var source) || Str(source, "name") is not { } resource)
            {
                continue;
            }

            // autoscaling/v2: target.type Utilization; v2beta1: targetAverageUtilization
            var percent = source.TryGetProperty("target", out var target) && Str(target, "type") == "Utilization" && target.TryGetProperty("averageUtilization", out var a) ? a.GetRawText()
                : source.TryGetProperty("targetAverageUtilization", out var b) ? b.GetRawText()
                : null;
            if (percent is not null)
            {
                yield return (resource, container ? Str(source, "container") : null, $"{percent}% of the request");
            }
        }
    }

    private static IEnumerable<InsightFinding> AutoscalerWithoutRequests(InsightRule rule, InsightInput input)
    {
        foreach (var hpa in input.OfKind("HorizontalPodAutoscaler"))
        {
            var kind = hpa.GetString("spec", "scaleTargetRef", "kind");
            var name = hpa.GetString("spec", "scaleTargetRef", "name");
            if (kind is null || name is null || input.OfKind(kind).FirstOrDefault(o => o.Name == name && o.Namespace == hpa.Namespace) is not { } target
                || InsightEngine.PodSpecOf(target) is not { } spec || !spec.TryGetProperty("containers", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                continue; // a kind we don't list (a CRD's), or not there: nothing to compare
            }

            var containers = list.EnumerateArray().ToList();
            foreach (var group in UtilizationTargets(hpa).GroupBy(t => t.Resource))
            {
                // a Resource metric needs every container's request; a ContainerResource one, its container's
                var missing = group.SelectMany(t => containers.Where(c => t.Container is null || Str(c, "name") == t.Container))
                    .Where(c => Quantity(c, "requests", group.Key) is null)
                    .Select(c => Str(c, "name") ?? "?").Distinct().ToList();
                if (missing.Count == 0)
                {
                    continue;
                }

                var evidence = new List<InsightEvidence>
                {
                    new("scales", $"{kind} {name}"),
                    new("on", $"{group.Key}: {string.Join("; ", group.Select(t => t.Target).Distinct())}"),
                    new($"containers without a {group.Key} request", string.Join(", ", missing)),
                };
                if (hpa.GetArray("status", "conditions").FirstOrDefault(c => Str(c, "type") == "ScalingActive" && Str(c, "status") == "False") is { ValueKind: JsonValueKind.Object } inactive)
                {
                    evidence.Add(new("ScalingActive", Str(inactive, "message") ?? Str(inactive, "reason") ?? "False"));
                }

                yield return new InsightFinding(rule, hpa, group.Key,
                    $"Scales {kind} {name} on {group.Key} use, but {(missing.Count == 1 ? $"container {missing[0]} has" : $"containers {string.Join(", ", missing)} have")} no {group.Key} request: it can't work out the use, so it doesn't scale",
                    evidence);
            }
        }
    }
}
