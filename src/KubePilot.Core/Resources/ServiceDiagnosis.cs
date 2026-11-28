using System.Text.Json;

namespace KubePilot.Resources;

/// <summary>A pod with some of a Service's selector labels but not all, and how each missing one differs.</summary>
public sealed record NearMiss(KubeObject Pod, IReadOnlyList<string> Differences);

/// <summary>A workload whose pod template carries the Service's selector labels, with its replica counts.</summary>
public sealed record ServiceBackend(KubeObject Workload, int Desired, int Ready);

/// <summary>Why a Service has no ready pods, and whether that's deliberate (its workload is scaled to 0).</summary>
/// <param name="Severe">A real fault (nothing creates the pods, or they aren't ready); false when deliberate.</param>
public sealed record ServiceDiagnosis(
    string Selector,
    int MatchingPods,
    int ReadyPods,
    IReadOnlyList<ServiceBackend> Backends,
    IReadOnlyList<NearMiss> NearMisses,
    string Summary,
    bool Severe);

/// <summary>
/// Explains a Service that nothing can reach: are there pods with its selector's labels, which workload should make
/// them and what state it's in, and (the usual typo) which pods nearly match and on which label.
/// </summary>
public static class ServiceDiagnoser
{
    private const int MaxNearMisses = 5;

    /// <summary>Null when the Service has ready pods (or no selector: ExternalName, hand-made Endpoints).</summary>
    /// <param name="pods">Pods in the Service's namespace (others are ignored).</param>
    /// <param name="workloads">Deployments, StatefulSets, DaemonSets and ReplicaSets in its namespace.</param>
    public static ServiceDiagnosis? Diagnose(KubeObject service, IEnumerable<KubeObject> pods, IEnumerable<KubeObject> workloads)
    {
        if (service.GetString("spec", "type") == "ExternalName" || LabelSelector.PodSelectorOf(service) is not { ValueKind: JsonValueKind.Object } selector)
        {
            return null;
        }

        var wanted = selector.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
        if (wanted.Count == 0)
        {
            return null;
        }

        var inNamespace = pods.Where(p => p.Namespace == service.Namespace && p.DeletionTimestamp is null).ToList();
        var matching = inNamespace.Where(p => LabelSelector.Matches(selector, p.Labels)).ToList();
        var ready = matching.Count(p => ClusterOverview.Classify(p, out _) == PodHealth.Running);
        if (ready > 0)
        {
            return null;
        }

        // workloads whose pod template would make matching pods (ReplicaSets only when no Deployment owns them)
        var backends = workloads
            .Where(w => w.Namespace == service.Namespace && w.DeletionTimestamp is null)
            .Where(w => w.Kind != "ReplicaSet" || !w.GetArray("metadata", "ownerReferences").Any())
            .Where(w => LabelSelector.Matches(selector, TemplateLabels(w)))
            .Select(w => w.Kind == "DaemonSet"
                ? new ServiceBackend(w, Int(w, "status", "desiredNumberScheduled"), Int(w, "status", "numberReady"))
                : new ServiceBackend(w, (int)(w.GetInt64("spec", "replicas") ?? 1), Int(w, "status", "readyReplicas")))
            .ToList();

        var nearMisses = inNamespace
            .Select(p => (Pod: p, Shared: wanted.Count(w => p.Labels.TryGetValue(w.Key, out var v) && v == w.Value)))
            .Where(x => x.Shared > 0 && x.Shared < wanted.Count)
            .OrderByDescending(x => x.Shared)
            .ThenBy(x => x.Pod.Name, StringComparer.Ordinal)
            .Take(MaxNearMisses)
            .Select(x => new NearMiss(x.Pod, wanted
                .Where(w => !x.Pod.Labels.TryGetValue(w.Key, out var v) || v != w.Value)
                .Select(w => x.Pod.Labels.TryGetValue(w.Key, out var v) ? $"{w.Key}: the pod has \"{v}\", the Service wants \"{w.Value}\"" : $"{w.Key}: the pod doesn't have it (the Service wants \"{w.Value}\")")
                .ToList()))
            .ToList();

        var selectorText = string.Join(", ", wanted.Select(w => $"{w.Key}={w.Value}"));
        var (summary, severe) = Summarise(matching.Count, backends, nearMisses);
        return new ServiceDiagnosis(selectorText, matching.Count, ready, backends, nearMisses, summary, severe);
    }

    private static (string Summary, bool Severe) Summarise(int matching, List<ServiceBackend> backends, List<NearMiss> nearMisses)
    {
        static string Name(KubeObject w) => $"{w.Kind?.ToLowerInvariant()}/{w.Name}";

        if (backends.Count > 0 && backends.All(b => b.Desired == 0))
        {
            return ($"its pods come from {string.Join(", ", backends.Select(b => Name(b.Workload)))}, scaled to 0", false);
        }

        if (backends.FirstOrDefault(b => b.Desired > 0) is { } wanting)
        {
            return matching == 0
                ? ($"{Name(wanting.Workload)} wants {wanting.Desired} pod{(wanting.Desired == 1 ? "" : "s")} but has none running", true)
                : ($"{Name(wanting.Workload)}'s {matching} pod{(matching == 1 ? "" : "s")} aren't ready", true);
        }

        if (matching > 0)
        {
            return (matching == 1 ? "its 1 pod isn't ready" : $"none of its {matching} pods are ready", true);
        }

        return nearMisses.Count > 0
            ? ($"no pods have all its selector's labels; closest: {nearMisses[0].Pod.Name} ({nearMisses[0].Differences[0]})", true)
            : ("nothing in its namespace creates pods with its selector's labels", true);
    }

    private static IReadOnlyDictionary<string, string> TemplateLabels(KubeObject workload) =>
        workload.Get("spec", "template", "metadata", "labels") is { ValueKind: JsonValueKind.Object } labels
            ? labels.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "")
            : new Dictionary<string, string>();

    private static int Int(KubeObject item, params string[] path) => (int)(item.GetInt64(path) ?? 0);
}
