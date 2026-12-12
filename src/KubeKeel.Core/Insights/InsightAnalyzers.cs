using System.Text.Json;
using KubeKeel.Metrics;
using KubeKeel.Resources;

namespace KubeKeel.Insights;

/// <param name="Kinds">What it needs listed.</param>
/// <param name="NeedsEverything">
/// It looks across objects ("no NetworkPolicy in the namespace"), so it only runs on a full scan, never on one object.
/// </param>
public sealed record InsightAnalyzer(string Name, IReadOnlyList<string> Kinds, bool NeedsEverything, Func<InsightRule, InsightInput, IEnumerable<InsightFinding>> Run)
{
    /// <summary>It compares what's asked for with use over time (<see cref="InsightInput.Usage"/>, from Prometheus).</summary>
    public bool NeedsHistory { get; init; }
}

/// <summary>
/// The built-in checks a YAML condition can't express: across objects, against metrics, or comparing two fields.
/// Their rule (title, why, fix, severity) is still YAML, so it can be replaced or turned off like any other.
/// </summary>
public static partial class InsightAnalyzers
{
    private static readonly IReadOnlyList<InsightAnalyzer> All =
    [
        new("oom-killed", ["Pod"], false, OomKilled),
        new("memory-near-limit", ["Pod"], false, MemoryNearLimit),
        new("quota-nearly-used", ["ResourceQuota"], false, QuotaNearlyUsed),
        new("no-disruption-budget", ["Deployment", "StatefulSet", "PodDisruptionBudget"], true, NoDisruptionBudget),
        new("no-network-policy", ["Namespace", "Pod", "NetworkPolicy"], true, NoNetworkPolicy),
        new("vulnerable-image", [.. InsightRule.PodSpecKinds], false, VulnerableImage),
        new("over-requested-cpu", RightSizingKinds, true, OverRequestedCpu) { NeedsHistory = true },
        new("over-requested-memory", RightSizingKinds, true, OverRequestedMemory) { NeedsHistory = true },
        new("cpu-throttled", RightSizingKinds, true, CpuThrottled) { NeedsHistory = true },
        new("unused-volume-claim", ["PersistentVolumeClaim", .. InsightRule.PodSpecKinds], true, UnusedVolumeClaim),
        new("autoscaler-without-requests", ["HorizontalPodAutoscaler", "Deployment", "StatefulSet", "ReplicaSet"], true, AutoscalerWithoutRequests),
    ];

    // ---------- images with known vulnerabilities (from scans run on the Vulnerabilities tab) ----------

    /// <summary>How many of an image's worst vulnerabilities a finding lists.</summary>
    public const int VulnerabilitiesShown = 5;

    private static IEnumerable<InsightFinding> VulnerableImage(InsightRule rule, InsightInput input)
    {
        var reported = new HashSet<(string, string, string)>();
        foreach (var item in InsightRule.PodSpecKinds.SelectMany(input.OfKind))
        {
            // a pod run by a workload is the workload's finding (one for a Deployment, not one per replica); on its own
            // (the details panel) it's reported where it is
            var owner = item.Kind == "Pod" && input.Complete ? InsightEngine.TopController(item, input) : null;
            if (input.Complete && item.Kind != "Pod" && InsightEngine.ControllerOf(item) is not null)
            {
                continue; // a ReplicaSet of a Deployment, a Job of a CronJob: its owner speaks for it
            }

            var reportOn = owner ?? item;
            foreach (var image in KubeKeel.Security.ImageScanner.ImagesOf(item))
            {
                // a pod's digest, else the image as written (a workload's template, or a scan run on the workload)
                if ((input.ImageScans(image.Reference) ?? input.ImageScans(image.Image)) is not { Problem: null } scan)
                {
                    continue;
                }

                var critical = scan.Count(KubeKeel.Security.VulnerabilitySeverity.Critical);
                var high = scan.Count(KubeKeel.Security.VulnerabilitySeverity.High);
                if (critical + high == 0 || !reported.Add((reportOn.Kind ?? "", reportOn.Key, image.Image)))
                {
                    continue; // medium and low stay on the Vulnerabilities tab: here, what needs doing
                }

                var worst = scan.Vulnerabilities
                    .Where(v => v.Severity >= KubeKeel.Security.VulnerabilitySeverity.High)
                    .Take(VulnerabilitiesShown)
                    .Select(v => new InsightEvidence(v.Id, $"{v.Severity.ToString().ToLowerInvariant()} in {v.Package} {v.InstalledVersion}{(v.FixedVersion is { } f ? $", fixed in {f}" : ", no fix yet")}"));
                var fixable = scan.Vulnerabilities.Count(v => v.Severity >= KubeKeel.Security.VulnerabilitySeverity.High && v.FixedVersion is not null);

                yield return new InsightFinding(rule, reportOn, image.Container,
                    $"{image.Container} runs {image.Image}: {Counted(critical, "critical")}{(critical > 0 && high > 0 ? ", " : "")}{Counted(high, "high")} known vulnerabilities ({fixable} fixable)",
                    [new("image", image.Reference), new("scanned", scan.ScannedAt.ToLocalTime().ToString("g")), .. worst])
                {
                    // critical vulnerabilities are; only high ones are a warning
                    Severity = critical > 0 ? InsightSeverity.Critical : InsightSeverity.Warning
                };
            }
        }
    }

    private static string Counted(int count, string what) => count == 0 ? "" : $"{count} {what}";

    public static IReadOnlyList<string> Names { get; } = All.Select(a => a.Name).ToList();

    public static InsightAnalyzer Get(string name) => All.Single(a => a.Name == name);

    /// <summary>Above this share of its memory limit, a container is close to being killed.</summary>
    public const decimal NearLimit = 0.9m;

    // ---------- killed for running out of memory ----------

    private static IEnumerable<InsightFinding> OomKilled(InsightRule rule, InsightInput input)
    {
        foreach (var pod in input.OfKind("Pod"))
        {
            var resources = ResourceMetrics.Containers(pod, input.PodMetrics.GetValueOrDefault(pod.Key)).ToDictionary(c => c.Container);
            foreach (var status in pod.GetArray("status", "containerStatuses"))
            {
                var name = Str(status, "name");
                var last = Terminated(status, "lastState") ?? Terminated(status, "state");
                if (name is null || last is not { } terminated || Str(terminated, "reason") != "OOMKilled")
                {
                    continue;
                }

                var r = resources.GetValueOrDefault(name);
                var limit = r?.Limits.Memory;
                var evidence = new List<InsightEvidence>
                {
                    new("memory limit", limit is { } l ? ResourceMetrics.FormatMemory(l) : "(not set: the node ran out)"),
                    new("memory request", r?.Requests.Memory is { } q ? ResourceMetrics.FormatMemory(q) : "(not set)"),
                    new("restarts", status.TryGetProperty("restartCount", out var rc) ? rc.GetRawText() : "?"),
                    new("last killed", Str(terminated, "finishedAt") ?? "?")
                };
                if (r?.Used?.Memory is { } used)
                {
                    evidence.Add(new("using now", ResourceMetrics.FormatMemory(used)));
                }

                yield return new InsightFinding(rule, pod, name,
                    limit is { } lim
                        ? $"{name} was killed for using more than its {ResourceMetrics.FormatMemory(lim)} memory limit"
                        : $"{name} was killed when the node ran out of memory (it has no memory limit)",
                    evidence)
                {
                    Item = status, // has the container's name, for the fix
                    Suggestions = new Dictionary<string, string> { ["memory"] = SuggestLimit(limit, r?.Used?.Memory) }
                };
            }
        }
    }

    /// <summary>
    /// A new memory limit: half as much again as the larger of the current limit and what it's using, rounded up
    /// to 64Mi; 512Mi when there's nothing to go on.
    /// </summary>
    public static string SuggestLimit(decimal? limit, decimal? used)
    {
        const decimal Mi = 1024 * 1024;
        var basis = Math.Max(limit ?? 0, used ?? 0);
        if (basis <= 0)
        {
            return "512Mi";
        }

        var mi = Math.Ceiling(basis * 1.5m / Mi / 64) * 64;
        return $"{mi:0}Mi";
    }

    private static JsonElement? Terminated(JsonElement status, string which) =>
        status.TryGetProperty(which, out var state) && state.ValueKind == JsonValueKind.Object && state.TryGetProperty("terminated", out var t) ? t : null;

    // ---------- close to the memory limit now ----------

    private static IEnumerable<InsightFinding> MemoryNearLimit(InsightRule rule, InsightInput input)
    {
        foreach (var pod in input.OfKind("Pod"))
        {
            if (input.PodMetrics.GetValueOrDefault(pod.Key) is not { } metrics)
            {
                continue;
            }

            foreach (var c in ResourceMetrics.Containers(pod, metrics))
            {
                if (c.MemoryOfLimit is { } share && share >= NearLimit)
                {
                    yield return new InsightFinding(rule, pod, c.Container,
                        $"{c.Container} is using {share:P0} of its memory limit",
                        [
                            new("using now", ResourceMetrics.FormatMemory(c.Used!.Value.Memory!.Value)),
                            new("memory limit", ResourceMetrics.FormatMemory(c.Limits.Memory!.Value)),
                            new("memory request", c.Requests.Memory is { } q ? ResourceMetrics.FormatMemory(q) : "(not set)")
                        ])
                    {
                        Item = pod.GetArray("spec", "containers").FirstOrDefault(e => Str(e, "name") == c.Container),
                        Suggestions = new Dictionary<string, string> { ["memory"] = SuggestLimit(c.Limits.Memory, c.Used?.Memory) }
                    };
                }
            }
        }
    }

    // ---------- a ResourceQuota nearly (or) used up ----------

    private static IEnumerable<InsightFinding> QuotaNearlyUsed(InsightRule rule, InsightInput input)
    {
        foreach (var quota in input.OfKind("ResourceQuota"))
        {
            if (quota.Get("status", "hard") is not { ValueKind: JsonValueKind.Object } hard || quota.Get("status", "used") is not { ValueKind: JsonValueKind.Object } used)
            {
                continue;
            }

            foreach (var limit in hard.EnumerateObject())
            {
                var max = ResourceMetrics.Parse(limit.Value.GetString());
                var now = used.TryGetProperty(limit.Name, out var u) ? ResourceMetrics.Parse(u.GetString()) : null;
                if (max is not > 0 || now is not { } n || n / max < NearLimit)
                {
                    continue;
                }

                var full = n >= max;
                yield return new InsightFinding(rule, quota, limit.Name,
                    full ? $"{limit.Name} is used up ({u.GetString()} of {limit.Value.GetString()}): new pods that need it are refused"
                         : $"{limit.Name} is {n / max:P0} used ({u.GetString()} of {limit.Value.GetString()})",
                    [new("used", u.GetString() ?? "?"), new("hard limit", limit.Value.GetString() ?? "?")])
                {
                    Severity = full ? InsightSeverity.Critical : rule.Severity
                };
            }
        }
    }

    // ---------- several replicas, but nothing keeps them up during a node drain ----------

    private static IEnumerable<InsightFinding> NoDisruptionBudget(InsightRule rule, InsightInput input)
    {
        var budgets = input.OfKind("PodDisruptionBudget").ToLookup(p => p.Namespace);
        foreach (var workload in input.OfKind("Deployment").Concat(input.OfKind("StatefulSet")))
        {
            var replicas = workload.GetInt64("spec", "replicas") ?? 1;
            if (replicas < 2)
            {
                continue; // one replica can't stay up through a drain anyway (that's another rule)
            }

            var labels = Labels(workload.Get("spec", "template", "metadata", "labels"));
            var covered = budgets[workload.Namespace].Any(b => b.Get("spec", "selector") is { } selector && LabelSelector.Matches(selector, labels));
            if (!covered)
            {
                yield return new InsightFinding(rule, workload, null,
                    $"{replicas} replicas, but no PodDisruptionBudget: a node drain can take them all down at once",
                    [
                        new("spec.replicas", replicas.ToString()),
                        new("PodDisruptionBudgets in the namespace", budgets[workload.Namespace].Any() ? string.Join(", ", budgets[workload.Namespace].Select(b => b.Name)) + " (none select its pods)" : "(none)")
                    ]);
            }
        }
    }

    // ---------- a namespace whose pods any other pod can reach ----------

    private static IEnumerable<InsightFinding> NoNetworkPolicy(InsightRule rule, InsightInput input)
    {
        var withPolicy = input.OfKind("NetworkPolicy").Select(p => p.Namespace).ToHashSet();
        var podCounts = input.OfKind("Pod").GroupBy(p => p.Namespace).ToDictionary(g => g.Key ?? "", g => g.Count());

        foreach (var ns in input.OfKind("Namespace"))
        {
            if (podCounts.GetValueOrDefault(ns.Name) is var pods and > 0 && !withPolicy.Contains(ns.Name))
            {
                yield return new InsightFinding(rule, ns, null,
                    $"No NetworkPolicy: any pod in the cluster can reach its {pods} pod{(pods == 1 ? "" : "s")}",
                    [new("NetworkPolicies", "(none)"), new("pods", pods.ToString())]);
            }
        }
    }

    // ---------- helpers ----------

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static IReadOnlyDictionary<string, string> Labels(JsonElement? map) =>
        map is { ValueKind: JsonValueKind.Object } m
            ? m.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "")
            : new Dictionary<string, string>();
}
