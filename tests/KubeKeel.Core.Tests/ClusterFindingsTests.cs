using KubeKeel.Helm;
using KubeKeel.Resources;
using static KubeKeel.Core.Tests.FakeKubeApi;

namespace KubeKeel.Core.Tests;

public class ClusterFindingsTests
{
    private static readonly DateTimeOffset Now = new(2025, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly OverviewTypes NoTypes = new(null, null, null, null, null, null, null, null, null, null);

    private static KubeObject Pod(string name, string state, bool ready = false, int restarts = 0) => new(Json($$$"""
        {"metadata":{"name":"{{{name}}}","namespace":"shop","creationTimestamp":"2025-01-01T10:00:00Z"},
         "spec":{"nodeName":"n1","containers":[{"name":"c"}]},
         "status":{"phase":"Running","containerStatuses":[{"name":"c","ready":{{{(ready ? "true" : "false")}}},"restartCount":{{{restarts}}},"state":{{{state}}}}]}}
        """), "Pod", "v1");

    private static KubeObject Deployment(string name, int replicas, int ready) => new(Json($$$"""
        {"metadata":{"name":"{{{name}}}","namespace":"shop"},"spec":{"replicas":{{{replicas}}}},"status":{"readyReplicas":{{{ready}}}}}
        """), "Deployment", "apps/v1");

    private static KubeObject Node(string name, bool ready) => new(Json($$$"""
        {"metadata":{"name":"{{{name}}}"},"status":{"conditions":[{"type":"Ready","status":"{{{(ready ? "True" : "False")}}}"}]}}
        """), "Node", "v1");

    private static HelmReleaseHistory Helm(string name, string status) =>
        new(new HelmRelease(name, "shop", 3, status, "nginx", "1.0.0", null, null, null, null, null, "", "", "Secret", $"sh.helm.release.v1.{name}.v3"), []);

    [Fact]
    public void FailingThingsComeFirst_ThenThoseToLookAt()
    {
        var summary = ClusterFindings.From(NoTypes,
            nodes: [Node("n1", true), Node("n2", false)],
            pods: [Pod("fine", """{"running":{}}""", ready: true), Pod("crash", """{"waiting":{"reason":"CrashLoopBackOff"}}""", restarts: 4)],
            workloads: [Deployment("down", 2, 0), Deployment("partly", 3, 2), Deployment("ok", 1, 1)],
            services: [], claims: [],
            helm: [Helm("shop", "failed"), Helm("blog", "deployed"), Helm("cms", "pending-upgrade")],
            podsListed: true, Now);

        Assert.Equal(["deployment/down", "helm/shop", "node/n2", "pod/crash"], summary.Findings.Where(f => f.Severe).Select(f => f.Label).Order());
        Assert.Equal(["deployment/partly", "helm/cms"], summary.Findings.Where(f => !f.Severe).Select(f => f.Label).Order());
        Assert.True(summary.Findings.TakeWhile(f => f.Severe).Count() == summary.Severe); // severe ones first
        Assert.Equal((1, 2, 2, 1), (summary.NodesReady, summary.NodesTotal, summary.PodsTotal, summary.PodsFailing));
        Assert.Equal("none of 2 ready", summary.Findings.Single(f => f.Label == "deployment/down").Why);
        Assert.Equal("shop/crash", summary.Findings.Single(f => f.Label == "pod/crash").Key);
    }

    [Fact]
    public void ServicesAreOnlyJudged_OnceThePodsAreListed()
    {
        var service = new KubeObject(Json("""{"metadata":{"name":"web","namespace":"shop"},"spec":{"selector":{"app":"web"}}}"""), "Service", "v1");

        var loading = ClusterFindings.From(NoTypes, [], [], [], [service], [], [], podsListed: false, Now);
        var listed = ClusterFindings.From(NoTypes, [], [], [], [service], [], [], podsListed: true, Now);

        Assert.Empty(loading.Findings);
        Assert.Contains(listed.Findings, f => f.Label == "svc/web");
    }

    [Fact]
    public void AHealthyCluster_HasNoFindings()
    {
        var summary = ClusterFindings.From(NoTypes, [Node("n1", true)], [Pod("fine", """{"running":{}}""", ready: true)],
            [Deployment("ok", 1, 1)], [], [], [Helm("blog", "deployed")], podsListed: true, Now);

        Assert.Empty(summary.Findings);
        Assert.Equal((0, 0), (summary.Severe, summary.Warnings));
    }
}
