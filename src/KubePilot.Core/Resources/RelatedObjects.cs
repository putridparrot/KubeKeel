using System.Text.Json;

namespace KubePilot.Resources;

/// <summary>
/// The pods related to an object, for its details panel: a workload's or Service's pods (by selector), a Node's
/// pods, the pods mounting a claim, and the pods using a ConfigMap, Secret or ServiceAccount.
/// </summary>
public static class RelatedObjects
{
    public static bool HasPods(KubeObject item) =>
        item.Kind is "Node" or "PersistentVolumeClaim" or "ConfigMap" or "Secret" or "ServiceAccount" ||
        (item.Kind != "Pod" && LabelSelector.PodSelectorOf(item) is not null);

    /// <summary>A heading for the list, e.g. "Pods on this node".</summary>
    public static string Title(KubeObject item) => item.Kind switch
    {
        "Node" => "Pods on this node",
        "PersistentVolumeClaim" => "Mounted by",
        "ConfigMap" or "Secret" => "Used by",
        "ServiceAccount" => "Pods running as this service account",
        "Service" => "Pods behind this service",
        _ => "Pods"
    };

    /// <summary>The namespace to watch pods in: the object's own, or every namespace for a (cluster-scoped) Node.</summary>
    public static string? PodNamespace(KubeObject item) => item.Kind == "Node" ? null : item.Namespace;

    public static IReadOnlyList<KubeObject> Pods(KubeObject item, IEnumerable<KubeObject> pods)
    {
        Func<KubeObject, bool> related = item.Kind switch
        {
            "Node" => pod => pod.GetString("spec", "nodeName") == item.Name,
            "PersistentVolumeClaim" => pod => Volumes(pod).Any(v => Str(v, "persistentVolumeClaim", "claimName") == item.Name),
            "ConfigMap" => pod => UsesConfigMap(pod, item.Name),
            "Secret" => pod => UsesSecret(pod, item.Name),
            "ServiceAccount" => pod => (pod.GetString("spec", "serviceAccountName") ?? "default") == item.Name,
            _ => LabelSelector.PodSelectorOf(item) is { } selector
                ? pod => LabelSelector.Matches(selector, pod.Labels)
                : _ => false
        };

        var ns = PodNamespace(item);
        return pods
            .Where(p => ns is null || p.Namespace == ns)
            .Where(related)
            .OrderBy(p => p.Namespace, StringComparer.Ordinal)
            .ThenBy(p => p.Name, StringComparer.Ordinal)
            .ToList();
    }

    private static bool UsesConfigMap(KubeObject pod, string name) =>
        Volumes(pod).Any(v => Str(v, "configMap", "name") == name || ProjectedSources(v).Any(s => Str(s, "configMap", "name") == name)) ||
        Containers(pod).Any(c =>
            Array(c, "envFrom").Any(e => Str(e, "configMapRef", "name") == name) ||
            Array(c, "env").Any(e => Str(e, "valueFrom", "configMapKeyRef", "name") == name));

    private static bool UsesSecret(KubeObject pod, string name) =>
        Volumes(pod).Any(v => Str(v, "secret", "secretName") == name || ProjectedSources(v).Any(s => Str(s, "secret", "name") == name)) ||
        pod.GetArray("spec", "imagePullSecrets").Any(s => Str(s, "name") == name) ||
        Containers(pod).Any(c =>
            Array(c, "envFrom").Any(e => Str(e, "secretRef", "name") == name) ||
            Array(c, "env").Any(e => Str(e, "valueFrom", "secretKeyRef", "name") == name));

    private static IEnumerable<JsonElement> Volumes(KubeObject pod) => pod.GetArray("spec", "volumes");

    private static IEnumerable<JsonElement> ProjectedSources(JsonElement volume) =>
        volume.TryGetProperty("projected", out var projected) ? Array(projected, "sources") : [];

    internal static IEnumerable<JsonElement> Containers(KubeObject pod) =>
        pod.GetArray("spec", "initContainers").Concat(pod.GetArray("spec", "containers"));

    internal static IEnumerable<JsonElement> Array(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
            : [];

    internal static string? Str(JsonElement element, params string[] path)
    {
        foreach (var name in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element))
            {
                return null;
            }
        }

        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }
}
