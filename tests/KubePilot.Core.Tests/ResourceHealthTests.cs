using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class ResourceHealthTests
{
    private static readonly DateTimeOffset Now = new(2025, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static KubeObject Obj(string json, string kind, string apiVersion = "v1") => new(Json(json), kind, apiVersion);

    [Fact]
    public void Supports_OnlyKindsWithAClearMeaning()
    {
        ResourceType T(string group, string kind) => new() { Group = group, Version = "v1", Kind = kind, Plural = kind.ToLowerInvariant() + "s" };

        Assert.True(ResourceHealth.Supports(T("", "Pod")));
        Assert.True(ResourceHealth.Supports(T("apps", "Deployment")));
        Assert.False(ResourceHealth.Supports(T("", "ConfigMap")));
    }

    [Fact]
    public void CrashLoopingPod_IsAProblem()
    {
        var pod = Obj("""
            {"metadata":{"name":"p"},"status":{"phase":"Running","containerStatuses":[
              {"name":"c","ready":false,"restartCount":4,"state":{"waiting":{"reason":"CrashLoopBackOff"}}}]}}
            """, "Pod");

        Assert.Equal(new Health(HealthLevel.Problem, "CrashLoopBackOff"), ResourceHealth.Of(pod, Now));
    }

    [Fact]
    public void Deployment_NotFullyReady_IsAWarning()
    {
        var deployment = Obj("""{"metadata":{"name":"web"},"spec":{"replicas":3},"status":{"readyReplicas":2}}""", "Deployment", "apps/v1");

        Assert.Equal(new Health(HealthLevel.Warning, "2/3 ready"), ResourceHealth.Of(deployment, Now));
    }

    [Theory]
    [InlineData("True", false, HealthLevel.Ok)]
    [InlineData("True", true, HealthLevel.Warning)]
    [InlineData("False", false, HealthLevel.Problem)]
    public void Node_ByReadinessAndCordon(string ready, bool cordoned, HealthLevel expected)
    {
        var node = Obj($$$"""
            {"metadata":{"name":"n"},"spec":{"unschedulable":{{{(cordoned ? "true" : "false")}}}},
             "status":{"conditions":[{"type":"Ready","status":"{{{ready}}}"}]}}
            """, "Node");

        Assert.Equal(expected, ResourceHealth.Of(node, Now).Level);
    }

    [Fact]
    public void FailedJob_AndLostClaim_AreProblems()
    {
        var job = Obj("""{"metadata":{"name":"j"},"status":{"failed":6,"conditions":[{"type":"Failed","status":"True"}]}}""", "Job", "batch/v1");
        var claim = Obj("""{"metadata":{"name":"c"},"status":{"phase":"Lost"}}""", "PersistentVolumeClaim");

        Assert.Equal(HealthLevel.Problem, ResourceHealth.Of(job, Now).Level);
        Assert.Equal(HealthLevel.Problem, ResourceHealth.Of(claim, Now).Level);
    }
}
