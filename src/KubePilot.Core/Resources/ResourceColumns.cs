using System.Globalization;
using System.Text.Json;
using k8s.Models;
using KubePilot.Extensions;

namespace KubePilot.Resources;

/// <summary>
/// A column in a resource list. <see cref="SortKey"/> lets e.g. Age sort by timestamp rather than by text.
/// </summary>
/// <param name="DefaultSort">The column the list is sorted by initially (otherwise Name).</param>
public sealed record ResourceColumn(
    string Title,
    Func<KubeObject, string?> Value,
    Func<KubeObject, IComparable?>? SortKey = null,
    bool DefaultSort = false)
{
    public IComparable? SortValue(KubeObject item) => SortKey is null ? Value(item) : SortKey(item);
}

/// <summary>
/// kubectl-like column definitions for built-in kinds. Unknown kinds get Namespace/Name/Age; CRDs get their
/// own printer columns via <see cref="ResourceColumnResolver"/>. Namespace is prepended for namespaced kinds.
/// </summary>
public static class ResourceColumns
{
    public static readonly ResourceColumn Namespace = new("Namespace", o => o.Namespace);
    public static readonly ResourceColumn Name = new("Name", o => o.Name);

    // sort by creation time, not text ("9d" > "10d" as strings); ascending age = youngest first
    public static readonly ResourceColumn Age = Time("Age", o => o.CreationTimestamp);

    /// <summary>The columns for a type: built-in columns when known, otherwise the defaults.</summary>
    public static IReadOnlyList<ResourceColumn> For(ResourceType type) =>
        TryGetBuiltIn(type, out var columns) ? columns : Default(type);

    public static IReadOnlyList<ResourceColumn> Default(ResourceType type) =>
        WithNamespace(type, [Name, Age]);

    public static bool TryGetBuiltIn(ResourceType type, out IReadOnlyList<ResourceColumn> columns)
    {
        if (BuiltIn.TryGetValue((type.Group, type.Kind), out var specific))
        {
            columns = WithNamespace(type, specific);
            return true;
        }

        columns = [];
        return false;
    }

    /// <summary>Prepends Namespace for namespaced types.</summary>
    public static IReadOnlyList<ResourceColumn> WithNamespace(ResourceType type, IReadOnlyList<ResourceColumn> columns) =>
        type.Namespaced ? [Namespace, .. columns] : columns;

    private static readonly Dictionary<(string Group, string Kind), ResourceColumn[]> BuiltIn = new()
    {
        // ---- core ----
        [("", "Pod")] =
        [
            Name,
            new("Ready", PodReady),
            new("Status", PodStatus),
            new("Restarts", PodRestarts, o => PodRestartCount(o)),
            Text("Node", "spec", "nodeName"),
            Text("IP", "status", "podIP"),
            Age
        ],
        [("", "Node")] =
        [
            Name,
            new("Status", NodeStatus),
            new("Roles", NodeRoles),
            Text("Version", "status", "nodeInfo", "kubeletVersion"),
            new("Internal IP", o => o.GetArray("status", "addresses")
                .Where(a => Str(a, "type") == "InternalIP").Select(a => Str(a, "address")).FirstOrDefault()),
            Age
        ],
        [("", "Namespace")] = [Name, Text("Status", "status", "phase"), Age],
        [("", "Service")] =
        [
            Name,
            Text("Type", "spec", "type"),
            Text("Cluster IP", "spec", "clusterIP"),
            new("External IP", ServiceExternalIp),
            new("Ports", ServicePorts),
            Age
        ],
        [("", "Endpoints")] = [Name, new("Endpoints", EndpointAddresses), Age],
        [("", "ConfigMap")] = [Name, CountSum("Data", "data", "binaryData"), Age],
        [("", "Secret")] = [Name, Text("Type", "type"), Count("Data", "data"), Age],
        [("", "ServiceAccount")] = [Name, Age],
        [("", "PersistentVolume")] =
        [
            Name,
            Text("Capacity", "spec", "capacity", "storage"),
            new("Access Modes", o => AccessModes(o.GetArray("spec", "accessModes"))),
            Text("Reclaim Policy", "spec", "persistentVolumeReclaimPolicy"),
            Text("Status", "status", "phase"),
            new("Claim", o => Join("/", o.GetString("spec", "claimRef", "namespace"), o.GetString("spec", "claimRef", "name"))),
            Text("Storage Class", "spec", "storageClassName"),
            Age
        ],
        [("", "PersistentVolumeClaim")] =
        [
            Name,
            Text("Status", "status", "phase"),
            Text("Volume", "spec", "volumeName"),
            Text("Capacity", "status", "capacity", "storage"),
            new("Access Modes", o => AccessModes(o.GetArray("status", "accessModes"))),
            Text("Storage Class", "spec", "storageClassName"),
            Age
        ],
        [("", "Event")] =
        [
            Time("Last Seen", EventTime, defaultSort: true),
            Text("Type", "type"),
            Text("Reason", "reason"),
            new("Object", o => Join("/", o.GetString("involvedObject", "kind")?.ToLowerInvariant(), o.GetString("involvedObject", "name"))),
            new("Count", o => (o.GetInt64("count") ?? 1).ToString(CultureInfo.InvariantCulture), o => o.GetInt64("count") ?? 1),
            Text("Message", "message")
        ],
        [("", "ReplicationController")] = [Name, Number("Desired", "spec", "replicas"), Number("Current", "status", "replicas"), Number("Ready", "status", "readyReplicas"), Age],
        [("", "ResourceQuota")] = [Name, Age],
        [("", "LimitRange")] = [Name, Age],
        [("", "PodTemplate")] = [Name, Age],
        [("", "ComponentStatus")] =
        [
            Name,
            new("Status", o => o.GetArray("conditions").Select(c => Str(c, "status") == "True" ? "Healthy" : "Unhealthy").FirstOrDefault()),
            new("Message", o => o.GetArray("conditions").Select(c => Str(c, "message")).FirstOrDefault()),
            new("Error", o => o.GetArray("conditions").Select(c => Str(c, "error")).FirstOrDefault())
        ],

        // ---- apps ----
        [("apps", "Deployment")] =
        [
            Name,
            new("Ready", o => $"{o.GetInt64("status", "readyReplicas") ?? 0}/{o.GetInt64("spec", "replicas") ?? 1}"),
            Number("Up-to-date", "status", "updatedReplicas"),
            Number("Available", "status", "availableReplicas"),
            Age
        ],
        [("apps", "ReplicaSet")] = [Name, Number("Desired", "spec", "replicas"), Number("Current", "status", "replicas"), Number("Ready", "status", "readyReplicas"), Age],
        [("apps", "StatefulSet")] = [Name, new("Ready", o => $"{o.GetInt64("status", "readyReplicas") ?? 0}/{o.GetInt64("spec", "replicas") ?? 1}"), Age],
        [("apps", "DaemonSet")] =
        [
            Name,
            Number("Desired", "status", "desiredNumberScheduled"),
            Number("Current", "status", "currentNumberScheduled"),
            Number("Ready", "status", "numberReady"),
            Number("Up-to-date", "status", "updatedNumberScheduled"),
            Number("Available", "status", "numberAvailable"),
            Age
        ],
        [("apps", "ControllerRevision")] =
        [
            Name,
            new("Controller", o => o.GetArray("metadata", "ownerReferences").Select(r => Join("/", Str(r, "kind")?.ToLowerInvariant(), Str(r, "name"))).FirstOrDefault()),
            Number("Revision", "revision"),
            Age
        ],

        // ---- batch ----
        [("batch", "Job")] =
        [
            Name,
            new("Status", JobStatus),
            new("Completions", o => $"{o.GetInt64("status", "succeeded") ?? 0}/{o.GetInt64("spec", "completions") ?? 1}"),
            new("Duration", JobDuration),
            Age
        ],
        [("batch", "CronJob")] =
        [
            Name,
            Text("Schedule", "spec", "schedule"),
            new("Suspend", o => o.Get("spec", "suspend") is { ValueKind: JsonValueKind.True } ? "True" : "False"),
            Count("Active", "status", "active"),
            Time("Last Schedule", o => o.GetTime("status", "lastScheduleTime")),
            Age
        ],

        // ---- autoscaling / policy ----
        [("autoscaling", "HorizontalPodAutoscaler")] =
        [
            Name,
            new("Reference", o => Join("/", o.GetString("spec", "scaleTargetRef", "kind"), o.GetString("spec", "scaleTargetRef", "name"))),
            Number("Min", "spec", "minReplicas"),
            Number("Max", "spec", "maxReplicas"),
            Number("Replicas", "status", "currentReplicas"),
            Age
        ],
        [("policy", "PodDisruptionBudget")] =
        [
            Name,
            Text("Min Available", "spec", "minAvailable"),
            Text("Max Unavailable", "spec", "maxUnavailable"),
            Number("Allowed Disruptions", "status", "disruptionsAllowed"),
            Age
        ],

        // ---- networking ----
        [("networking.k8s.io", "Ingress")] =
        [
            Name,
            Text("Class", "spec", "ingressClassName"),
            new("Hosts", o => JoinAll(o.GetArray("spec", "rules").Select(r => Str(r, "host") ?? "*"))),
            new("Address", o => JoinAll(o.GetArray("status", "loadBalancer", "ingress").Select(i => Str(i, "ip") ?? Str(i, "hostname")))),
            Age
        ],
        [("networking.k8s.io", "IngressClass")] = [Name, Text("Controller", "spec", "controller"), Age],
        [("networking.k8s.io", "NetworkPolicy")] =
        [
            Name,
            new("Pod Selector", o => o.Get("spec", "podSelector", "matchLabels") is { ValueKind: JsonValueKind.Object } labels
                ? JoinAll(labels.EnumerateObject().Select(l => $"{l.Name}={l.Value.GetString()}"))
                : "<all>"),
            Age
        ],
        [("discovery.k8s.io", "EndpointSlice")] =
        [
            Name,
            Text("Address Type", "addressType"),
            new("Ports", o => JoinAll(o.GetArray("ports").Select(p => p.TryGetProperty("port", out var port) ? port.GetRawText() : null))),
            new("Endpoints", o => Abbreviate(o.GetArray("endpoints").SelectMany(e => Strings(e, "addresses")))),
            Age
        ],

        // ---- rbac ----
        [("rbac.authorization.k8s.io", "Role")] = [Name, Age],
        [("rbac.authorization.k8s.io", "ClusterRole")] = [Name, Age],
        [("rbac.authorization.k8s.io", "RoleBinding")] = BindingColumns(),
        [("rbac.authorization.k8s.io", "ClusterRoleBinding")] = BindingColumns(),

        // ---- storage ----
        [("storage.k8s.io", "StorageClass")] =
        [
            new("Name", o => o.Annotations.TryGetValue("storageclass.kubernetes.io/is-default-class", out var d) && d == "true" ? $"{o.Name} (default)" : o.Name),
            Text("Provisioner", "provisioner"),
            Text("Reclaim Policy", "reclaimPolicy"),
            Text("Volume Binding Mode", "volumeBindingMode"),
            new("Allow Expansion", o => o.Get("allowVolumeExpansion") is { ValueKind: JsonValueKind.True } ? "true" : "false"),
            Age
        ],
        [("storage.k8s.io", "CSIDriver")] =
        [
            Name,
            Text("Attach Required", "spec", "attachRequired"),
            Text("Pod Info On Mount", "spec", "podInfoOnMount"),
            new("Modes", o => JoinAll(o.GetArray("spec", "volumeLifecycleModes").Select(m => m.GetString()))),
            Age
        ],
        [("storage.k8s.io", "VolumeAttachment")] =
        [
            Name,
            Text("Attacher", "spec", "attacher"),
            Text("PV", "spec", "source", "persistentVolumeName"),
            Text("Node", "spec", "nodeName"),
            Text("Attached", "status", "attached"),
            Age
        ],

        // ---- cluster-level ----
        [("coordination.k8s.io", "Lease")] = [Name, Text("Holder", "spec", "holderIdentity"), Age],
        [("scheduling.k8s.io", "PriorityClass")] = [Name, Number("Value", "value"), new("Global Default", o => o.Get("globalDefault") is { ValueKind: JsonValueKind.True } ? "true" : "false"), Age],
        [("node.k8s.io", "RuntimeClass")] = [Name, Text("Handler", "handler"), Age],
        [("apiregistration.k8s.io", "APIService")] =
        [
            Name,
            new("Service", o => o.Get("spec", "service") is { ValueKind: JsonValueKind.Object } service
                ? Join("/", Str(service, "namespace"), Str(service, "name"))
                : "Local"),
            new("Available", o => o.GetArray("status", "conditions")
                .Where(c => Str(c, "type") == "Available")
                .Select(c => Str(c, "status") == "True" ? "True" : $"{Str(c, "status")} ({Str(c, "reason")})")
                .FirstOrDefault()),
            Age
        ],
        [("apiextensions.k8s.io", "CustomResourceDefinition")] =
        [
            Name,
            Text("Group", "spec", "group"),
            Text("Kind", "spec", "names", "kind"),
            Text("Scope", "spec", "scope"),
            Age
        ],
        [("certificates.k8s.io", "CertificateSigningRequest")] =
        [
            Name,
            Text("Signer", "spec", "signerName"),
            Text("Requestor", "spec", "username"),
            new("Condition", o => JoinAll(o.GetArray("status", "conditions").Select(c => Str(c, "type"))) is { Length: > 0 } c ? c : "Pending"),
            Age
        ],
        [("flowcontrol.apiserver.k8s.io", "FlowSchema")] =
        [
            Name,
            Text("Priority Level", "spec", "priorityLevelConfiguration", "name"),
            Number("Matching Precedence", "spec", "matchingPrecedence"),
            Text("Distinguisher Method", "spec", "distinguisherMethod", "type"),
            Age
        ],
        [("flowcontrol.apiserver.k8s.io", "PriorityLevelConfiguration")] = [Name, Text("Type", "spec", "type"), Age],
        [("admissionregistration.k8s.io", "MutatingWebhookConfiguration")] = [Name, Count("Webhooks", "webhooks"), Age],
        [("admissionregistration.k8s.io", "ValidatingWebhookConfiguration")] = [Name, Count("Webhooks", "webhooks"), Age],

        // ---- metrics (list-only, polled) ----
        [("metrics.k8s.io", "PodMetrics")] =
        [
            Name,
            new("CPU", o => FormatCpu(SumUsage(o.GetArray("containers"), "cpu")), o => SumUsage(o.GetArray("containers"), "cpu")),
            new("Memory", o => FormatMemory(SumUsage(o.GetArray("containers"), "memory")), o => SumUsage(o.GetArray("containers"), "memory")),
            Text("Window", "window")
        ],
        [("metrics.k8s.io", "NodeMetrics")] =
        [
            Name,
            new("CPU", o => FormatCpu(Usage(o.Get("usage"), "cpu")), o => Usage(o.Get("usage"), "cpu")),
            new("Memory", o => FormatMemory(Usage(o.Get("usage"), "memory")), o => Usage(o.Get("usage"), "memory"))
        ]
    };

    private static ResourceColumn[] BindingColumns() =>
    [
        Name,
        new("Role", o => Join("/", o.GetString("roleRef", "kind"), o.GetString("roleRef", "name"))),
        new("Users", o => Subjects(o, "User")),
        new("Groups", o => Subjects(o, "Group")),
        new("Service Accounts", o => JoinAll(o.GetArray("subjects")
            .Where(s => Str(s, "kind") == "ServiceAccount")
            .Select(s => Join("/", Str(s, "namespace"), Str(s, "name"))))),
        Age
    ];

    // ---------- column builders ----------

    private static ResourceColumn Text(string title, params string[] path) => new(title, o => o.GetString(path));

    /// <summary>A number (0 when absent, as kubectl shows replica counts), sorted numerically.</summary>
    private static ResourceColumn Number(string title, params string[] path) =>
        new(title, o => (o.GetInt64(path) ?? 0).ToString(CultureInfo.InvariantCulture), o => o.GetInt64(path) ?? 0);

    /// <summary>The number of entries in the object/array at a path (e.g. a CronJob's status.active).</summary>
    private static ResourceColumn Count(string title, params string[] path) =>
        new(title, o => Size(o.Get(path)).ToString(CultureInfo.InvariantCulture), o => Size(o.Get(path)));

    /// <summary>The total entries across several top-level properties (e.g. a ConfigMap's data + binaryData).</summary>
    private static ResourceColumn CountSum(string title, params string[] properties)
    {
        int Total(KubeObject o) => properties.Sum(p => Size(o.Get(p)));
        return new ResourceColumn(title, o => Total(o).ToString(CultureInfo.InvariantCulture), o => Total(o));
    }

    private static ResourceColumn Time(string title, Func<KubeObject, DateTimeOffset?> time, bool defaultSort = false) =>
        new(title,
            o => time(o) is { } t ? ((DateTime?)t.UtcDateTime).ToAge() : string.Empty,
            o => time(o) is { } t ? -t.ToUnixTimeSeconds() : null,
            defaultSort);

    // ---------- kind-specific helpers ----------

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
            return Str(waiting, "reason") ?? "Waiting";
        }

        if (state.TryGetProperty("terminated", out var terminated))
        {
            var exitCode = terminated.TryGetProperty("exitCode", out var e) && e.TryGetInt32(out var code) ? code : 0;
            if (!includeCompleted && exitCode == 0)
            {
                return null; // an init container that finished successfully
            }

            if (Str(terminated, "reason") is { Length: > 0 } text)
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
            .Select(s => s.TryGetProperty("lastState", out var last) && last.TryGetProperty("terminated", out var t)
                ? ParseTime(Str(t, "finishedAt"))
                : null)
            .Max();

        return count > 0 && lastFinished is { } finished
            ? $"{count} ({((DateTime?)finished.UtcDateTime).ToAge()} ago)"
            : count.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Ready/NotReady/Unknown from the Ready condition, plus SchedulingDisabled when cordoned.</summary>
    public static string NodeStatus(KubeObject node)
    {
        var ready = node.GetArray("status", "conditions").FirstOrDefault(c => Str(c, "type") == "Ready");
        var status = ready.ValueKind == JsonValueKind.Object
            ? Str(ready, "status") switch { "True" => "Ready", "False" => "NotReady", _ => "Unknown" }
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

    public static string ServiceExternalIp(KubeObject service)
    {
        var ingress = service.GetArray("status", "loadBalancer", "ingress").Select(i => Str(i, "ip") ?? Str(i, "hostname")).OfType<string>().ToList();
        var external = service.GetArray("spec", "externalIPs").Select(i => i.GetString()).OfType<string>();
        var all = ingress.Concat(external).ToList();

        if (all.Count > 0)
        {
            return string.Join(",", all);
        }

        return service.GetString("spec", "type") switch
        {
            "LoadBalancer" => "<pending>",
            "ExternalName" => service.GetString("spec", "externalName") ?? "<none>",
            _ => "<none>"
        };
    }

    /// <summary>e.g. "80:30080/TCP,443/TCP" like kubectl.</summary>
    public static string ServicePorts(KubeObject service) =>
        JoinAll(service.GetArray("spec", "ports").Select(p =>
        {
            var port = p.TryGetProperty("port", out var value) ? value.GetRawText() : "?";
            var nodePort = p.TryGetProperty("nodePort", out var np) ? $":{np.GetRawText()}" : "";
            return $"{port}{nodePort}/{Str(p, "protocol") ?? "TCP"}";
        })) is { Length: > 0 } text ? text : "<none>";

    /// <summary>"ip:port" for each address/port pair, abbreviated like kubectl ("a, b, c + 4 more...").</summary>
    public static string EndpointAddresses(KubeObject endpoints) =>
        Abbreviate(endpoints.GetArray("subsets").SelectMany(subset =>
        {
            var ips = subset.TryGetProperty("addresses", out var a) ? a.EnumerateArray().Select(x => Str(x, "ip")).OfType<string>().ToList() : [];
            var ports = subset.TryGetProperty("ports", out var p) ? p.EnumerateArray().Select(x => x.TryGetProperty("port", out var n) ? n.GetRawText() : null).OfType<string>().ToList() : [];
            return ports.Count == 0 ? ips : ips.SelectMany(ip => ports.Select(port => $"{ip}:{port}"));
        }));

    public static string JobStatus(KubeObject job)
    {
        var conditions = job.GetArray("status", "conditions")
            .Where(c => Str(c, "status") == "True")
            .Select(c => Str(c, "type"))
            .ToList();

        if (conditions.Contains("Failed")) return "Failed";
        if (conditions.Contains("Complete")) return "Complete";
        if (conditions.Contains("Suspended")) return "Suspended";
        return (job.GetInt64("status", "active") ?? 0) > 0 ? "Running" : "Pending";
    }

    public static string JobDuration(KubeObject job)
    {
        if (job.GetTime("status", "startTime") is not { } start)
        {
            return string.Empty;
        }

        var end = job.GetTime("status", "completionTime") ?? DateTimeOffset.UtcNow;
        var duration = end - start;
        return duration.TotalDays >= 1 ? $"{(int)duration.TotalDays}d"
            : duration.TotalHours >= 1 ? $"{(int)duration.TotalHours}h{duration.Minutes}m"
            : duration.TotalMinutes >= 1 ? $"{(int)duration.TotalMinutes}m{duration.Seconds}s"
            : $"{(int)duration.TotalSeconds}s";
    }

    /// <summary>When an event last happened: lastTimestamp, else eventTime/series, else creation.</summary>
    public static DateTimeOffset? EventTime(KubeObject e) =>
        e.GetTime("lastTimestamp") ?? e.GetTime("series", "lastObservedTime") ?? e.GetTime("eventTime") ?? e.CreationTimestamp;

    // ---------- small utilities ----------

    private static string Subjects(KubeObject binding, string kind) =>
        JoinAll(binding.GetArray("subjects").Where(s => Str(s, "kind") == kind).Select(s => Str(s, "name")));

    private static string AccessModes(IEnumerable<JsonElement> modes) =>
        JoinAll(modes.Select(m => m.GetString() switch
        {
            "ReadWriteOnce" => "RWO",
            "ReadOnlyMany" => "ROX",
            "ReadWriteMany" => "RWX",
            "ReadWriteOncePod" => "RWOP",
            var other => other
        }));

    private static decimal SumUsage(IEnumerable<JsonElement> containers, string resource) =>
        containers.Sum(c => c.TryGetProperty("usage", out var usage) ? Usage(usage, resource) : 0);

    private static decimal Usage(JsonElement? usage, string resource) =>
        usage is { ValueKind: JsonValueKind.Object } u && u.TryGetProperty(resource, out var q) && q.GetString() is { } text
            ? ParseQuantity(text)
            : 0;

    private static decimal ParseQuantity(string text)
    {
        try
        {
            return new ResourceQuantity(text).ToDecimal();
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static string FormatCpu(decimal cores) => $"{Math.Round(cores * 1000)}m";

    private static string FormatMemory(decimal bytes) => $"{Math.Round(bytes / (1024 * 1024))}Mi";

    private static string Abbreviate(IEnumerable<string?> values, int max = 3)
    {
        var list = values.OfType<string>().ToList();
        if (list.Count == 0)
        {
            return "<none>";
        }

        return list.Count <= max ? string.Join(",", list) : $"{string.Join(",", list.Take(max))} + {list.Count - max} more...";
    }

    private static IEnumerable<string?> Strings(JsonElement element, string property) =>
        element.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Select(v => v.GetString())
            : [];

    private static int Size(JsonElement? element) => element switch
    {
        { ValueKind: JsonValueKind.Object } o => o.EnumerateObject().Count(),
        { ValueKind: JsonValueKind.Array } a => a.GetArrayLength(),
        _ => 0
    };

    private static string? Str(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string Join(string separator, params string?[] parts) =>
        string.Join(separator, parts.Where(p => !string.IsNullOrEmpty(p)));

    private static string JoinAll(IEnumerable<string?> values) => string.Join(",", values.Where(v => !string.IsNullOrEmpty(v)));

    private static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;
}
