namespace KubePilot.Resources;

/// <summary>A navigation section, e.g. "Workloads", with its resource types in display order.</summary>
public sealed record ResourceCategory(string Name, IReadOnlyList<ResourceType> Types);

/// <summary>
/// Organises discovered resource types for navigation: built-in kinds go into familiar sections
/// (Workloads, Network, ...) in a sensible order; custom resources are grouped by API group.
/// </summary>
public static class ResourceCatalog
{
    public const string CustomResourcesPrefix = "Custom: ";

    private static readonly (string Category, (string Group, string Kind)[] Kinds)[] Sections =
    [
        ("Workloads",
        [
            ("", "Pod"), ("apps", "Deployment"), ("apps", "StatefulSet"), ("apps", "DaemonSet"), ("apps", "ReplicaSet"),
            ("batch", "Job"), ("batch", "CronJob"), ("autoscaling", "HorizontalPodAutoscaler"),
            ("policy", "PodDisruptionBudget"), ("", "ReplicationController"), ("", "PodTemplate"), ("apps", "ControllerRevision")
        ]),
        ("Network",
        [
            ("", "Service"), ("networking.k8s.io", "Ingress"), ("networking.k8s.io", "IngressClass"),
            ("networking.k8s.io", "NetworkPolicy"), ("", "Endpoints"), ("discovery.k8s.io", "EndpointSlice"),
            ("networking.k8s.io", "IPAddress"), ("networking.k8s.io", "ServiceCIDR")
        ]),
        ("Config",
        [
            ("", "ConfigMap"), ("", "Secret"), ("", "ResourceQuota"), ("", "LimitRange"),
            ("scheduling.k8s.io", "PriorityClass"), ("node.k8s.io", "RuntimeClass"),
            ("coordination.k8s.io", "Lease"), ("coordination.k8s.io", "LeaseCandidate")
        ]),
        ("Storage",
        [
            ("", "PersistentVolumeClaim"), ("", "PersistentVolume"), ("storage.k8s.io", "StorageClass"),
            ("storage.k8s.io", "VolumeAttachment"), ("storage.k8s.io", "VolumeAttributesClass"),
            ("storage.k8s.io", "CSIDriver"), ("storage.k8s.io", "CSINode"), ("storage.k8s.io", "CSIStorageCapacity"),
            ("storagemigration.k8s.io", "StorageVersionMigration")
        ]),
        ("Access Control",
        [
            ("", "ServiceAccount"), ("rbac.authorization.k8s.io", "Role"), ("rbac.authorization.k8s.io", "RoleBinding"),
            ("rbac.authorization.k8s.io", "ClusterRole"), ("rbac.authorization.k8s.io", "ClusterRoleBinding"),
            ("certificates.k8s.io", "CertificateSigningRequest"), ("certificates.k8s.io", "ClusterTrustBundle")
        ]),
        ("Cluster",
        [
            ("", "Namespace"), ("", "Node"), ("", "Event"), ("metrics.k8s.io", "NodeMetrics"), ("metrics.k8s.io", "PodMetrics"),
            ("apiextensions.k8s.io", "CustomResourceDefinition"), ("apiregistration.k8s.io", "APIService"),
            ("", "ComponentStatus"), ("flowcontrol.apiserver.k8s.io", "FlowSchema"),
            ("flowcontrol.apiserver.k8s.io", "PriorityLevelConfiguration"), ("internal.apiserver.k8s.io", "StorageVersion")
        ]),
        ("Admission",
        [
            ("admissionregistration.k8s.io", "ValidatingWebhookConfiguration"),
            ("admissionregistration.k8s.io", "MutatingWebhookConfiguration"),
            ("admissionregistration.k8s.io", "ValidatingAdmissionPolicy"),
            ("admissionregistration.k8s.io", "ValidatingAdmissionPolicyBinding"),
            ("admissionregistration.k8s.io", "MutatingAdmissionPolicy"),
            ("admissionregistration.k8s.io", "MutatingAdmissionPolicyBinding")
        ]),
        ("Dynamic Resources",
        [
            ("resource.k8s.io", "DeviceClass"), ("resource.k8s.io", "ResourceClaim"),
            ("resource.k8s.io", "ResourceClaimTemplate"), ("resource.k8s.io", "ResourceSlice")
        ])
    ];

    // Duplicates of a type served under another group; listing both would just show the same data twice.
    private static readonly HashSet<(string Group, string Kind)> Hidden =
    [
        ("events.k8s.io", "Event")
    ];

    // Groups that belong to Kubernetes itself; unknown kinds in these go to "Other" rather than "Custom".
    private static bool IsBuiltInGroup(string group) =>
        group.Length == 0 || group.EndsWith(".k8s.io", StringComparison.Ordinal) ||
        group is "apps" or "batch" or "autoscaling" or "policy";

    private static readonly Dictionary<(string, string), (int Section, int Order)> Positions =
        Sections.SelectMany((section, s) => section.Kinds.Select((kind, k) => (kind, s, k)))
            .ToDictionary(x => x.kind, x => (x.s, x.k));

    /// <summary>
    /// Groups the listable types into categories. Types that can't be listed (e.g. bindings, reviews) are left out.
    /// </summary>
    public static IReadOnlyList<ResourceCategory> Categorize(IEnumerable<ResourceType> types)
    {
        var listable = types.Where(t => t.CanList && !Hidden.Contains((t.Group, t.Kind))).ToList();

        var known = Sections
            .Select((section, index) => new ResourceCategory(section.Category, listable
                .Where(t => Positions.TryGetValue((t.Group, t.Kind), out var p) && p.Section == index)
                .OrderBy(t => Positions[(t.Group, t.Kind)].Order)
                .ToList()))
            .Where(c => c.Types.Count > 0);

        var unplaced = listable.Where(t => !Positions.ContainsKey((t.Group, t.Kind))).ToList();

        var other = unplaced.Where(t => IsBuiltInGroup(t.Group)).OrderBy(t => t.Title, StringComparer.OrdinalIgnoreCase).ToList();

        var custom = unplaced.Where(t => !IsBuiltInGroup(t.Group))
            .GroupBy(t => t.Group)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ResourceCategory(CustomResourcesPrefix + g.Key, g.OrderBy(t => t.Title, StringComparer.OrdinalIgnoreCase).ToList()));

        return
        [
            .. known,
            .. other.Count > 0 ? [new ResourceCategory("Other", other)] : Array.Empty<ResourceCategory>(),
            .. custom
        ];
    }

    /// <summary>Whether a type matches a nav search: title, plural, kind, short names or group, case-insensitive.</summary>
    public static bool MatchesSearch(ResourceType type, string? search)
    {
        if (string.IsNullOrWhiteSpace(search))
        {
            return true;
        }

        var term = search.Trim();
        return type.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               type.Plural.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               type.Kind.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               type.Group.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               type.ShortNames.Any(s => s.Equals(term, StringComparison.OrdinalIgnoreCase));
    }
}
