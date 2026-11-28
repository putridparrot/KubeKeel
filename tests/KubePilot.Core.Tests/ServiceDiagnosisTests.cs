using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class ServiceDiagnosisTests
{
    // placeholders rather than interpolation: the JSON ends in runs of braces
    private static KubeObject Service(string selector) => new(Json("""
        {"metadata":{"name":"web","namespace":"shop"},"spec":{"selector":SELECTOR}}
        """.Replace("SELECTOR", selector)), "Service", "v1");

    private static KubeObject Pod(string name, string labels, bool ready = true) => new(Json("""
        {"metadata":{"name":"NAME","namespace":"shop","labels":LABELS},"spec":{"containers":[{"name":"c"}]},
         "status":{"phase":"Running","containerStatuses":[{"name":"c","ready":READY,"restartCount":0,"state":{"running":{}}}]}}
        """.Replace("NAME", name).Replace("LABELS", labels).Replace("READY", ready ? "true" : "false")), "Pod", "v1");

    private static KubeObject Deployment(string name, string labels, int replicas, int ready) => new(Json("""
        {"metadata":{"name":"NAME","namespace":"shop"},"spec":{"replicas":REPLICAS,"template":{"metadata":{"labels":LABELS}}},
         "status":{"readyReplicas":READY}}
        """.Replace("NAME", name).Replace("LABELS", labels).Replace("REPLICAS", replicas.ToString()).Replace("READY", ready.ToString())), "Deployment", "apps/v1");

    [Fact]
    public void ReadyPods_NoDiagnosis()
    {
        Assert.Null(ServiceDiagnoser.Diagnose(Service("""{"app":"web"}"""), [Pod("web-1", """{"app":"web"}""")], []));
    }

    [Fact]
    public void ScaledToZero_IsDeliberate_NotSevere()
    {
        var d = ServiceDiagnoser.Diagnose(Service("""{"app":"web"}"""), [], [Deployment("web", """{"app":"web"}""", 0, 0)])!;

        Assert.False(d.Severe);
        Assert.Equal("its pods come from deployment/web, scaled to 0", d.Summary);
    }

    [Fact]
    public void WorkloadWithNoPods_SaysWhichAndHowMany()
    {
        var d = ServiceDiagnoser.Diagnose(Service("""{"app":"web"}"""), [], [Deployment("web", """{"app":"web"}""", 3, 0)])!;

        Assert.True(d.Severe);
        Assert.Equal("deployment/web wants 3 pods but has none running", d.Summary);
    }

    [Fact]
    public void Typo_ShowsTheNearMissAndTheDifferingLabel()
    {
        var pods = new[]
        {
            Pod("web-7", """{"app":"web","tier":"frontend"}"""),
            Pod("db-1", """{"app":"db"}""")
        };

        var d = ServiceDiagnoser.Diagnose(Service("""{"app":"web","tier":"api"}"""), pods, [])!;

        Assert.Equal("app=web, tier=api", d.Selector);
        Assert.Equal("web-7", d.NearMisses.Single().Pod.Name);
        Assert.Equal("tier: the pod has \"frontend\", the Service wants \"api\"", d.NearMisses[0].Differences.Single());
        Assert.StartsWith("no pods have all its selector's labels; closest: web-7", d.Summary);
    }

    [Fact]
    public void NothingAtAll_SaysSo()
    {
        var d = ServiceDiagnoser.Diagnose(Service("""{"app":"ghost"}"""), [Pod("web-1", """{"app":"web"}""")], [])!;

        Assert.Equal("nothing in its namespace creates pods with its selector's labels", d.Summary);
        Assert.Empty(d.NearMisses);
    }

    [Fact]
    public void Fixes_ScaledToZero_ScaleUpOrDeleteTheService()
    {
        var d = ServiceDiagnoser.Diagnose(Service("""{"app":"web"}"""), [], [Deployment("worker", """{"app":"web"}""", 0, 0)])!;

        Assert.Equal(["kubectl scale deployment/worker --replicas=1 -n shop", "kubectl delete service/web -n shop"], d.Fixes.Select(f => f.Command));
    }

    [Fact]
    public void Fixes_Typo_PatchesTheSelectorToThePodsLabels()
    {
        var pods = new[] { Pod("web-7", """{"app":"web","tier":"frontend"}""") };

        var d = ServiceDiagnoser.Diagnose(Service("""{"app":"web","tier":"api","zone":"eu"}"""), pods, [])!;

        Assert.Equal("""kubectl patch service/web -n shop --type merge -p '{"spec":{"selector":{"app":"web","tier":"frontend","zone":null}}}'""",
            d.Fixes[0].Command);
        Assert.Null(d.Fixes[1].Command); // fixing the pod template is described, not scripted
    }

    [Fact]
    public void Fixes_NotReady_DescribeAndLogsThePod()
    {
        var d = ServiceDiagnoser.Diagnose(Service("""{"app":"web"}"""), [Pod("web-1", """{"app":"web"}""", ready: false)], [])!;

        Assert.Equal(["kubectl describe pod/web-1 -n shop", "kubectl logs pod/web-1 -n shop"], d.Fixes.Select(f => f.Command));
    }

    [Fact]
    public void PodsNotReady_AreCounted()
    {
        var d = ServiceDiagnoser.Diagnose(Service("""{"app":"web"}"""), [Pod("web-1", """{"app":"web"}""", ready: false)], [])!;

        Assert.Equal((1, 0), (d.MatchingPods, d.ReadyPods));
        Assert.Equal("its 1 pod isn't ready", d.Summary);
    }
}
