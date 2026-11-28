using System.Globalization;
using System.Text.Json;

namespace KubePilot.Resources;

/// <summary>A reference from a pod to another object, which the UI turns into a link.</summary>
/// <param name="Kind">"ConfigMap", "Secret", "PersistentVolumeClaim" or "Node".</param>
public sealed record ObjectRef(string Kind, string Name, string? Namespace)
{
    public string Key => KubeObject.KeyFor(Namespace, Name);
}

/// <summary>One environment variable, or (with <see cref="IsEnvFrom"/>) a whole ConfigMap/Secret imported by envFrom.</summary>
/// <param name="Value">A literal value; null when it comes from somewhere (see <see cref="Source"/>).</param>
/// <param name="Source">Where the value comes from, e.g. "secret db, key password" or "field metadata.name".</param>
public sealed record EnvVar(string Name, string? Value, string? Source, ObjectRef? Ref, bool IsEnvFrom = false);

public sealed record VolumeMount(string Name, string MountPath, bool ReadOnly, string? SubPath);

/// <param name="Kind">"Liveness", "Readiness" or "Startup".</param>
public sealed record ProbeInfo(string Kind, string Description);

/// <param name="Type">The volume source, e.g. "configMap", "persistentVolumeClaim", "emptyDir".</param>
public sealed record VolumeInfo(string Name, string Type, string? Detail, ObjectRef? Ref);

public sealed record ContainerDetails(string Name, IReadOnlyList<EnvVar> Env, IReadOnlyList<VolumeMount> Mounts, IReadOnlyList<ProbeInfo> Probes);

public sealed record SchedulingDetails(
    ObjectRef? Node,
    IReadOnlyDictionary<string, string> NodeSelector,
    IReadOnlyList<string> Tolerations,
    bool HasAffinity,
    string? ServiceAccount,
    string? PriorityClass,
    string? QosClass,
    string? RestartPolicy,
    bool HostNetwork);

/// <summary>The parts of a pod spec that kubectl describe shows but a list can't: env, mounts, probes, volumes, scheduling.</summary>
public static class PodSpecDetails
{
    public static IReadOnlyList<ContainerDetails> Containers(KubeObject pod) =>
        pod.GetArray("spec", "initContainers").Concat(pod.GetArray("spec", "containers"))
            .Where(c => Str(c, "name") is not null)
            .Select(c => new ContainerDetails(Str(c, "name")!, Env(c, pod.Namespace), Mounts(c), Probes(c)))
            .ToList();

    public static IReadOnlyList<EnvVar> Env(JsonElement container, string? ns)
    {
        var list = new List<EnvVar>();
        foreach (var from in RelatedObjects.Array(container, "envFrom"))
        {
            var prefix = Str(from, "prefix");
            if (RelatedObjects.Str(from, "configMapRef", "name") is { } cm)
            {
                list.Add(new EnvVar(prefix is null ? "(all keys)" : $"{prefix}*", null, $"all keys of configMap {cm}", new ObjectRef("ConfigMap", cm, ns), IsEnvFrom: true));
            }
            else if (RelatedObjects.Str(from, "secretRef", "name") is { } secret)
            {
                list.Add(new EnvVar(prefix is null ? "(all keys)" : $"{prefix}*", null, $"all keys of secret {secret}", new ObjectRef("Secret", secret, ns), IsEnvFrom: true));
            }
        }

        foreach (var env in RelatedObjects.Array(container, "env"))
        {
            var name = Str(env, "name") ?? "";
            if (!env.TryGetProperty("valueFrom", out var from))
            {
                list.Add(new EnvVar(name, Str(env, "value") ?? "", null, null));
                continue;
            }

            if (from.TryGetProperty("configMapKeyRef", out var cmKey) && Str(cmKey, "name") is { } cm)
            {
                list.Add(new EnvVar(name, null, $"configMap {cm}, key {Str(cmKey, "key")}", new ObjectRef("ConfigMap", cm, ns)));
            }
            else if (from.TryGetProperty("secretKeyRef", out var secretKey) && Str(secretKey, "name") is { } secret)
            {
                list.Add(new EnvVar(name, null, $"secret {secret}, key {Str(secretKey, "key")}", new ObjectRef("Secret", secret, ns)));
            }
            else if (RelatedObjects.Str(from, "fieldRef", "fieldPath") is { } field)
            {
                list.Add(new EnvVar(name, null, $"field {field}", null));
            }
            else if (RelatedObjects.Str(from, "resourceFieldRef", "resource") is { } resource)
            {
                list.Add(new EnvVar(name, null, $"resource {resource}", null));
            }
            else
            {
                list.Add(new EnvVar(name, null, "(from elsewhere)", null));
            }
        }

        return list;
    }

    public static IReadOnlyList<VolumeMount> Mounts(JsonElement container) =>
        RelatedObjects.Array(container, "volumeMounts")
            .Select(m => new VolumeMount(Str(m, "name") ?? "", Str(m, "mountPath") ?? "",
                m.TryGetProperty("readOnly", out var ro) && ro.ValueKind == JsonValueKind.True, Str(m, "subPath")))
            .ToList();

    public static IReadOnlyList<ProbeInfo> Probes(JsonElement container) =>
        new[] { ("Liveness", "livenessProbe"), ("Readiness", "readinessProbe"), ("Startup", "startupProbe") }
            .Where(p => container.TryGetProperty(p.Item2, out var probe) && probe.ValueKind == JsonValueKind.Object)
            .Select(p => new ProbeInfo(p.Item1, DescribeProbe(container.GetProperty(p.Item2))))
            .ToList();

    /// <summary>e.g. "HTTP GET :8080/healthz · after 5s, every 10s, timeout 1s, fails after 3".</summary>
    public static string DescribeProbe(JsonElement probe)
    {
        string action;
        if (probe.TryGetProperty("httpGet", out var http))
        {
            var verb = $"HTTP{(Str(http, "scheme") == "HTTPS" ? "S" : "")} GET";
            var path = Str(http, "path") ?? "/";
            action = Port(http) is { } port && !int.TryParse(port, out _)
                ? $"{verb} {path} on port {port}" // a named port: ":liveness-probe/health" reads badly
                : $"{verb} :{Port(http)}{path}";
        }
        else if (probe.TryGetProperty("tcpSocket", out var tcp))
        {
            action = $"TCP {PortText(tcp)}";
        }
        else if (probe.TryGetProperty("grpc", out var grpc))
        {
            action = $"gRPC {PortText(grpc)}";
        }
        else if (probe.TryGetProperty("exec", out var exec))
        {
            action = "exec " + string.Join(" ", RelatedObjects.Array(exec, "command").Select(a => a.GetString()));
        }
        else
        {
            action = "probe";
        }

        // Kubernetes defaults when unset: period 10s, timeout 1s, failure threshold 3
        var timing = new List<string>();
        if (Int(probe, "initialDelaySeconds") is > 0 and var delay)
        {
            timing.Add($"after {delay}s");
        }

        timing.Add($"every {Int(probe, "periodSeconds") ?? 10}s");
        timing.Add($"timeout {Int(probe, "timeoutSeconds") ?? 1}s");
        timing.Add($"fails after {Int(probe, "failureThreshold") ?? 3}");
        return $"{action} · {string.Join(", ", timing)}";
    }

    public static IReadOnlyList<VolumeInfo> Volumes(KubeObject pod) =>
        pod.GetArray("spec", "volumes").Select(v => Volume(v, pod.Namespace)).ToList();

    private static VolumeInfo Volume(JsonElement v, string? ns)
    {
        var name = Str(v, "name") ?? "";
        if (RelatedObjects.Str(v, "configMap", "name") is { } cm)
        {
            return new VolumeInfo(name, "configMap", cm, new ObjectRef("ConfigMap", cm, ns));
        }

        if (RelatedObjects.Str(v, "secret", "secretName") is { } secret)
        {
            return new VolumeInfo(name, "secret", secret, new ObjectRef("Secret", secret, ns));
        }

        if (RelatedObjects.Str(v, "persistentVolumeClaim", "claimName") is { } claim)
        {
            return new VolumeInfo(name, "persistentVolumeClaim", claim, new ObjectRef("PersistentVolumeClaim", claim, ns));
        }

        if (RelatedObjects.Str(v, "hostPath", "path") is { } hostPath)
        {
            return new VolumeInfo(name, "hostPath", hostPath, null);
        }

        if (v.TryGetProperty("emptyDir", out var emptyDir))
        {
            var medium = Str(emptyDir, "medium");
            var limit = Str(emptyDir, "sizeLimit");
            return new VolumeInfo(name, "emptyDir", string.Join(", ", new[] { medium, limit is null ? null : $"limit {limit}" }.OfType<string>()) is { Length: > 0 } d ? d : null, null);
        }

        if (v.TryGetProperty("projected", out var projected))
        {
            var sources = RelatedObjects.Array(projected, "sources")
                .Select(s => s.EnumerateObject().FirstOrDefault() is { Name: var kind, Value: var value } ? $"{kind}{(Str(value, "name") is { } n ? $" {n}" : "")}" : null)
                .OfType<string>();
            return new VolumeInfo(name, "projected", string.Join(", ", sources), null);
        }

        // any other source: its type is the one property besides the name
        var type = v.EnumerateObject().Select(p => p.Name).FirstOrDefault(n => n != "name") ?? "unknown";
        return new VolumeInfo(name, type, null, null);
    }

    public static SchedulingDetails Scheduling(KubeObject pod)
    {
        var nodeSelector = pod.Get("spec", "nodeSelector") is { ValueKind: JsonValueKind.Object } selector
            ? selector.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "")
            : new Dictionary<string, string>();

        var tolerations = pod.GetArray("spec", "tolerations").Select(t =>
        {
            var key = Str(t, "key");
            var op = Str(t, "operator") ?? "Equal";
            var value = Str(t, "value");
            var effect = Str(t, "effect");
            var seconds = Int(t, "tolerationSeconds");
            var what = key is null ? "everything"
                : op == "Exists" ? $"{key} (any value)"
                : string.IsNullOrEmpty(value) ? key
                : $"{key}={value}";
            return $"{what}{(effect is null ? "" : $": {effect}")}{(seconds is null ? "" : $" for {seconds}s")}";
        }).ToList();

        var node = pod.GetString("spec", "nodeName");
        return new SchedulingDetails(
            node is null ? null : new ObjectRef("Node", node, null),
            nodeSelector,
            tolerations,
            pod.Get("spec", "affinity") is { ValueKind: JsonValueKind.Object } affinity && affinity.EnumerateObject().Any(),
            pod.GetString("spec", "serviceAccountName") ?? "default",
            pod.GetString("spec", "priorityClassName"),
            pod.GetString("status", "qosClass"),
            pod.GetString("spec", "restartPolicy"),
            pod.Get("spec", "hostNetwork")?.ValueKind == JsonValueKind.True);
    }

    private static string PortText(JsonElement element) =>
        Port(element) is { } port && !int.TryParse(port, out _) ? $"port {port}" : $":{Port(element)}";

    private static string? Port(JsonElement element) =>
        element.TryGetProperty("port", out var port)
            ? port.ValueKind == JsonValueKind.Number ? port.GetRawText() : port.GetString()
            : null;

    private static string? Str(JsonElement element, string name) => RelatedObjects.Str(element, name);

    private static int? Int(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.TryGetInt32(out var i) ? i : null;
}
