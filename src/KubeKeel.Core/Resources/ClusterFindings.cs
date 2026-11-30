using KubeKeel.Helm;

namespace KubeKeel.Resources;

/// <summary>One thing wrong in a cluster, as the Overview would list it.</summary>
/// <param name="Label">"pod/web-1", "deployment/api", "node/n1", "helm/shop".</param>
/// <param name="Type">The object's type, to link to it (null for Helm releases, which have their own page).</param>
/// <param name="Key">The object's key in its list ("namespace/name"), for the link's selection.</param>
public sealed record ClusterFinding(string Label, string? Namespace, string Why, bool Severe, ResourceType? Type, string Key);

/// <summary>A cluster (or one namespace of it) at a glance: its counts, and what's wrong, worst first.</summary>
public sealed record ClusterFindingsSummary(
    int NodesReady,
    int NodesTotal,
    int PodsTotal,
    int PodsFailing,
    int PodsPending,
    int WorkloadsNotReady,
    IReadOnlyList<ClusterFinding> Findings)
{
    public int Severe => Findings.Count(f => f.Severe);
    public int Warnings => Findings.Count - Severe;
}

/// <summary>
/// The Overview's findings as one list, for showing several clusters side by side (Problems across clusters): pods
/// failing or stuck, workloads not fully available, nodes not ready or under pressure, Services with no ready pods,
/// volume claims stuck or lost, Helm releases failed or pending. Severe ones first, then by namespace and name.
/// </summary>
public static class ClusterFindings
{
    public static ClusterFindingsSummary From(
        OverviewTypes types,
        IReadOnlyList<KubeObject> nodes,
        IReadOnlyList<KubeObject> pods,
        IReadOnlyList<KubeObject> workloads,
        IReadOnlyList<KubeObject> services,
        IReadOnlyList<KubeObject> claims,
        IReadOnlyList<HelmReleaseHistory> helm,
        bool podsListed,
        DateTimeOffset now,
        Func<string, KubeKeel.Security.ImageScan?>? imageScans = null)
    {
        var findings = new List<ClusterFinding>();
        var nodeSummary = ClusterOverview.Nodes(nodes);
        var podSummary = ClusterOverview.Pods(pods, now);

        findings.AddRange(podSummary.Problems.Select(p => new ClusterFinding(
            $"pod/{p.Pod.Name}", p.Pod.Namespace, $"{p.Status}{(p.Restarts > 0 ? $", {p.Restarts} restarts" : "")}{(p.Why.Length > 0 ? $": {p.Why}" : "")}",
            p.Health == PodHealth.Failing, types.Pods, p.Pod.Key)));

        findings.AddRange(ClusterOverview.Workloads(workloads).Select(w => new ClusterFinding(
            $"{w.Item.Kind?.ToLowerInvariant()}/{w.Item.Name}", w.Item.Namespace,
            w.Desired > 0 && w.Ready == 0 ? $"none of {w.Desired} ready" : $"{w.Ready} of {w.Desired} ready",
            w.Desired > 0 && w.Ready == 0, TypeOf(types, w.Item), w.Item.Key)));

        findings.AddRange(nodeSummary.Problems.Select(n => new ClusterFinding(
            $"node/{n.Name}", null, ResourceColumns.NodeStatus(n), true, types.Nodes, n.Key)));

        findings.AddRange(ClusterOverview.NodePressure(nodes)
            .Where(p => nodeSummary.Problems.All(n => n.Name != p.Node.Name)) // a node not ready says so already
            .Select(p => new ClusterFinding($"node/{p.Node.Name}", null, p.Condition, true, types.Nodes, p.Node.Key)));

        // only once the pods are listed: an empty (loading or refused) pod list would make every Service look broken
        if (podsListed)
        {
            findings.AddRange(ClusterOverview.Services(services, pods, workloads).Select(s => new ClusterFinding(
                $"svc/{s.Service.Name}", s.Service.Namespace, s.Diagnosis.Summary, s.Diagnosis.Severe, types.Services, s.Service.Key)));
        }

        findings.AddRange(claims
            .Select(c => (Claim: c, Health: ResourceHealth.Of(c, now)))
            .Where(c => c.Health.Level != HealthLevel.Ok)
            .Select(c => new ClusterFinding($"pvc/{c.Claim.Name}", c.Claim.Namespace, c.Health.Reason ?? "not bound",
                c.Health.Level == HealthLevel.Problem, types.Claims, c.Claim.Key)));

        // images scanned (Vulnerabilities tab, or Insights' Scan images) with critical or high vulnerabilities: one per image
        if (imageScans is not null)
        {
            findings.AddRange(KubeKeel.Security.ImageScanner.Vulnerable(pods, imageScans).Select(v => new ClusterFinding(
                $"image/{v.Image.Image}", v.Pods[0].Namespace, $"known vulnerabilities: {v.Summary}", v.Critical > 0, types.Pods, v.Pods[0].Key)));
        }

        findings.AddRange(helm.Where(h => h.Latest.IsFailed || h.Latest.IsPending).Select(h => new ClusterFinding(
            $"helm/{h.Latest.Name}", h.Latest.Namespace, $"{h.Latest.Status} (revision {h.Latest.Revision})",
            h.Latest.IsFailed, null, h.Latest.Key)));

        return new ClusterFindingsSummary(
            nodeSummary.Ready, nodeSummary.Total, podSummary.Total,
            podSummary.Count(PodHealth.Failing), podSummary.Count(PodHealth.Pending),
            ClusterOverview.Workloads(workloads).Count,
            findings.OrderByDescending(f => f.Severe).ThenBy(f => f.Namespace, StringComparer.Ordinal).ThenBy(f => f.Label, StringComparer.Ordinal).ToList());
    }

    private static ResourceType? TypeOf(OverviewTypes types, KubeObject item) => item.Kind switch
    {
        "Deployment" => types.Deployments,
        "StatefulSet" => types.StatefulSets,
        "DaemonSet" => types.DaemonSets,
        _ => null
    };
}
